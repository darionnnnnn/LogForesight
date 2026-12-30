/**
 * 回覆處理狀態 modal（共用元件）：欄位、必填規則與狀態值域只有這一份——
 * 值域與風險日詳情的問題層級狀態一致（core 的 IssueHandlingStatuses）。
 *
 * 分工：`openWorkOrderReplyModal` 只負責「填什麼、怎麼驗」；「回覆哪些對象、打哪支端點」
 * 由呼叫端以 `submit` 帶進來。處理人工作頁的兩條動線（整張單／單內選取主機）與
 * 問題查詢的「依問題」視角都走這顆 modal，兩邊各寫一份遲早會漂移成兩套必填規則。
 * 入口的顯示條件（「這個問題／這張單的處理人是自己」）由呼叫端判斷——後端另有同一條限制。
 */

import { api, getCurrentUser } from '../core/api.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { toast, withBusy, showDetailModal, bindPastDateCheck, renderChips, button as makeButton } from '../core/ui.js';
import { copyText } from '../core/clipboard.js';
import { clearModalGuard, holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { createHostPicker } from './reply-host-picker.js';
import { attachNoteEditor } from '../core/note-editor.js';
import { statusMeta, statusesWhere, isNoFixClosure, replyableCount, MAX_DUE_DATE_DAYS, ESCALATED_NOTE_HINT, NO_CONDITION_FIELDS_TEXT } from '../core/handling-statuses.js';
import { statusNote } from '../core/elements.js';
import { todayLocal, toLocalDateString, dateAfterDays, scopeCountText } from '../core/format.js';
import { reveal, swap } from '../core/motion.js';

/**
 * 處理人可回覆的狀態：由 core/handling-statuses.js 的 replyable 衍生（不含「未處理」——
 * 要退回請由管理者處理，後端 IssueStatusValidation.ValidateReply 也會擋）。
 * escalated：「我處理不了，需要上報」——非結案，後端會即時通知 admin 群組決定結案或重新指派
 */
const STATUS_OPTIONS = statusesWhere(s => s.replyable).map(s => ({ value: s.value, label: s.label, shortLabel: s.shortLabel ?? s.label }));

/** 觀察中的快捷天數與預設天數（與風險日處理面板同一組：今天＋N 天） */
const OBSERVE_QUICK_DAYS = [3, 7, 14];
const OBSERVE_DEFAULT_DAYS = 7;

/** 復發建議「請管理員評估」預填的說明（使用者已輸入說明時不覆蓋） */
const RECURRENCE_ESCALATE_NOTE = '重複發生，請評估調整規則或靜音';

/**
 * 不處理類（不處理、誤報、已知雜訊）的後果說明：處理人單方面結案，之後不會再派給任何人。
 * 處理人回覆表單與風險日詳情的處理面板共用這一句，不各寫一份。
 * multiHosts＝一次涵蓋多台主機或多張單（「這些主機的這個問題」）；
 * multiIssues＝一次涵蓋同一台主機的多個問題（「這台主機的這些問題」）。
 * releases＝這些問題的「不再打擾」滿 30 天會自動解除（高嚴重度或重大，由伺服器的 dismissalReleases 布林決定，前端不判斷嚴重度）：
 * 改寫成「30 天內不再派工，之後仍在發生會重新派工」；多個問題只要有一個不適用（永久）就維持原句，不對永久的說成會重新派工。
 */
export function noFixConsequenceText({ multiHosts = false, multiIssues = false, releases = false } = {}) {
    const subject = multiHosts ? '這些主機的這個問題' : (multiIssues ? '這台主機的這些問題' : '這台主機的這個問題');
    if (releases) return `${subject}30 天內不再派工，之後仍在發生會重新派工。`;
    return `${subject}之後不會再派給任何人；需要恢復請找管理者。`;
}

/**
 * @param {object} options
 * @param {string} options.title modal 標題
 * @param {string} options.targetText 最上方的對象說明（呼叫端決定，例如「本單進行中 96 台中的 5 台」）
 * @param {(payload: {status: string, note: string|null, dueDate: string|null}) => Promise<any>} options.submit
 *        呼叫端提供的送出函式；成功與否的訊息由呼叫端自己出。回覆請求要帶 `{ silent: true }`：
 *        被拒（400／403）的訊息由這個彈窗常駐顯示，其他 API 錯誤由這裡補 toast
 * @param {(info?: {restRemaining: number}) => void} [options.onApplied] 送出成功後的重新載入；
 *        info.restRemaining＞0＝部分主機以結案類送出並直接接「下一張」、這張單還有進行中主機（呼叫端不要把這張單標成已處理）
 * @param {(error: Error) => (Promise<string|void>|string|void)} [options.onRejected]
 *        被拒（400 單已結案／成員已非進行中、403 單已改派）時呼叫：呼叫端在這裡重新載入頁面資料，
 *        可回傳一段取代伺服器訊息的說明（例如補上新處理人）；草稿不清
 * @param {string} options.draftKey 草稿識別（必填）：可區分回覆對象的字串，下次打開同一批對象會還原草稿
 * @param {{issueLabel?: string, hostCount?: number}} [options.aiContext] 「AI 整理」的問題脈絡；hostCount 是對象的不重複主機數，
 *        一次回覆多張不同問題的單時不帶 issueLabel
 * @param {string|null} [options.reuseIssueKey] 「沿用此問題上次的說明」的完整問題簽章；
 *        沒有單一明確的簽章（例如一次回覆多張單）時傳 null，不顯示沿用連結
 * @param {(payload: {status: string, note: string|null, dueDate: string|null}) => void} [options.onNext]
 *        有值時在「送出」旁多一顆「送出並回覆下一張」：送出成功後關閉彈窗並以這次送出的內容呼叫它；
 *        送出失敗或必填沒過時停在原彈窗
 * @param {boolean} [options.dismissalReleases] 這次涵蓋的問題「不再打擾」滿 30 天會自動解除（伺服器的 dismissalReleases；多張單要全部都是才傳 true）：
 *        不處理類的後果說明改寫成「30 天內不再派工，之後仍在發生會重新派工」
 * @param {boolean} [options.multiTarget] 這次涵蓋多台主機或多張單：不處理類的後果說明改用複數說法
 * @param {boolean} [options.multiIssues] 這次涵蓋同一台主機的多個問題（主機詳情「這台的交辦」）：後果說明改指「這台主機的這些問題」
 * @param {string} [options.initialStatus] 結論按鈕的初始選取（「下一張」沿用上一張的結論）；不傳＝不預選，必須自己選
 * @param {string|null} [options.previousNote] 上一張的說明：有值時說明欄上方顯示「帶入上一張的說明」連結
 * @param {{load: (params: {page: number, pageSize: number, hostNames: string[]|null}) => Promise<object>}} [options.picker]
 *        有值時對象是「全部進行中主機」的彈窗多一個「只回覆部分主機」切換：就地面板列出進行中成員讓人勾選或貼上主機名；
 *        勾選後送出時 submit 的第二個參數是勾選的 caseId 陣列（沒切換時為 undefined，呼叫端用預設對象）
 * @param {number} [options.cases] 對象的件數（一台主機的一個問題），與 aiContext.hostCount 一起寫在送出鈕與提示上；issueCount 有給時不用
 * @param {number} [options.issueCount] 對象以問題計（主機詳情「這台的交辦」）時的問題數；送出鈕寫「結案 N 個問題」
 * @param {boolean} [options.partialTarget] 呼叫端傳進來的對象本身就是部分主機（例如成員表勾選的幾台）
 * @param {{hosts: number, unit?: 'issue'|'orders'}} [options.recurrence] 這次涵蓋的主機裡有幾台是反覆發生（復發）的問題：hosts > 0 時彈窗頂端提示，
 *        並在結論按鈕前列三個建議（還在處理、觀察 7 日、請管理員評估）；沒有或 0 台不顯示。建議只是預選結論並預填，不擋其他結論
 * @param {{remaining: (result: any) => Promise<number>, submitRest: (payload: object, context?: {batch: boolean}) => Promise<any>}} [options.followUp]
 *        部分主機以結案類結論回覆時處理「其餘 N 台」：remaining 取剩下的進行中台數，submitRest 以 caseIds 為空
 *        （＝全部進行中，也就是剩下的）送出。兩種走法：
 *        1. 同表單設定：在「只回覆部分主機」模式選了結案類結論，結論下方多一段「其餘 N 台一起設為…（選填）」
 *           （N＝面板的進行中總台數－已勾選台數，面板還沒取得總台數時不出現）；選了就在同一次送出依序送勾選的與其餘的，
 *           兩次都成功才關閉。此時 submit／submitRest 的最後一個參數是 { batch: true }，呼叫端不出成功訊息，由彈窗出合併的一則；
 *        2. 沒選其餘結論：勾選的送出成功、單還有進行中主機時，彈窗不關閉，改問「其餘 N 台要一起設為…」。
 *        第一次是非結案類（處理中、觀察中、上報）時不提示、直接關閉。需要 submit 回傳 API 回應
 */
export function openWorkOrderReplyModal({ title, targetText, draftKey, submit, onApplied, onRejected, aiContext = {}, reuseIssueKey = null, onNext, initialStatus, previousNote, multiTarget = false, picker: pickerOptions, partialTarget = false, followUp, recurrence, dismissalReleases = false, multiIssues = false, issueCount, cases }) {
    let modal = null;   // showDetailModal 回傳的控制代碼，送出成功後以 close() 關閉
    const body = document.createElement('div');
    const form = document.createElement('form');
    form.noValidate = true;   // 超過字數的 customValidity 走下方手動驗證，不跳原生泡泡

    const hint = document.createElement('div');
    hint.className = 'lf-hint mb-3';
    form.appendChild(hint);

    // 部分主機：切換成就地面板（不另開 modal）；rest＝部分回覆結案後問「其餘 N 台」
    let picking = false;
    let mode = 'whole';
    let remainingScope = null;   // rest 模式的對象 { hosts, cases }
    // 對象裡每台只有一個問題：任何子集的台數都等於件數
    const oneEach = aiContext.hostCount === cases;
    let fetchedRestHosts = null;   // 沒勾選的其餘台數（每台一個問題時不必問伺服器）
    let restQueryKey = '';
    // 面板一列是一件：每台只有一個問題時數「台」，否則數「件」
    const picker = pickerOptions ? createHostPicker({ load: pickerOptions.load, unit: oneEach ? '台' : '件', onChange: () => { syncHint(); syncRecurrence(); syncRest(); syncSubmitState(); } }) : null;
    const pickToggle = makeButton('只回覆部分主機', { onClick: () => togglePicking() });
    pickToggle.id = 'wo-reply-pick-toggle';
    pickToggle.classList.add('mb-3', picker ? 'd-inline-block' : 'd-none');
    form.appendChild(pickToggle);
    if (picker) form.appendChild(picker.element);
    /** 多張單部分失敗後剩下的對象（呼叫端給的說明）；取代開窗時的台數 */
    let remainingText = null;
    function syncHint() {
        const target = mode === 'rest'
            ? hostsPhrase('其餘', remainingScope, '進行中主機')
            : (picking ? hostsPhrase('選取的', pickedScope()) : (remainingText ? `剩下的 ${remainingText}` : targetText));
        hint.textContent = `套用對象：${target}；每台主機的交辦會連同它涵蓋的日期一起更新。`;
    }
    syncHint();
    function togglePicking() {
        picking = !picking;
        reveal(picker.element, picking);
        pickToggle.textContent = picking ? '改為回覆全部進行中主機' : '只回覆部分主機';
        // 進行中總台數在第一頁載入後才知道：載入完再算一次「其餘 N 台」
        if (picking) Promise.resolve(picker.open()).then(() => syncRest());
        syncHint();
        syncRecurrence();
        syncRest();
        syncSubmitState();
    }

    // 被拒訊息：常駐到使用者按「關閉訊息」為止（不是自動消失的 toast），草稿與表單內容保留
    const rejectBox = document.createElement('div');
    rejectBox.id = 'wo-reply-rejected';
    rejectBox.className = 'mb-3 d-none';
    form.appendChild(rejectBox);

    // 復發提示與三個建議（有復發主機才有）：放在結論按鈕之前，點了等於選對應結論並預填
    const recurrenceHosts = recurrence?.hosts > 0 ? recurrence.hosts : 0;
    // 計數單位：一般入口是主機；主機詳情「這台的交辦」是同一台主機的多個問題，改用「個問題」；
    // 多張單（'orders'）各單的台數不能相加（同一台會重複算），不寫數字
    const recurrenceByIssue = multiIssues || recurrence?.unit === 'issue';
    const recurrenceText = count => (recurrence?.unit === 'orders' ? '其中有反覆發生的問題。' : recurrenceByIssue ? `其中 ${count} 個問題是反覆發生的。` : `其中 ${count} 台是反覆發生的問題。`)
        + '結案後又出現，建議先看原因：';
    const recurrenceHint = recurrenceHosts > 0 ? statusNote('info', recurrenceText(recurrenceHosts)) : null;
    const suggestRow = recurrenceHosts > 0 ? document.createElement('div') : null;
    if (recurrenceHint) {
        recurrenceHint.id = 'wo-reply-recurrence';
        recurrenceHint.classList.add('mb-2');
        suggestRow.id = 'wo-reply-suggest';
        suggestRow.className = 'd-flex flex-wrap gap-2 mb-3';
        suggestRow.dataset.lfEdits = '';   // 按一下就選定結論：算輸入（core/modal-guard.js）
        form.append(recurrenceHint, suggestRow);
    }

    /**
     * 提示與建議跟著「回覆對象」重算：整單沿用呼叫端給的台數；切到部分主機後是勾選成員中 isRecurrence 的不重複主機數
     * （同一台的多個簽章只算一台）；「其餘 N 台」續問不適用（復發台數是原對象的）。0 台時提示與三個建議都收起。
     */
    function syncRecurrence() {
        if (!recurrenceHint) return;
        let count = recurrenceHosts;
        if (mode === 'rest' || remainingText) count = 0;   // 對象變了，開窗時的數字不再適用
        else if (picking) count = distinctHosts([...picker.selected.values()].filter(item => item?.isRecurrence));
        if (count > 0) recurrenceHint.textContent = recurrenceText(count);
        recurrenceHint.classList.toggle('d-none', count === 0);
        suggestRow.classList.toggle('d-none', count === 0);
    }

    // 結論：一排單選按鈕（與風險日處理面板同一個 renderChips 與 .lf-handling__chips 樣式），預設不選
    const statusLabel = document.createElement('div');
    statusLabel.className = 'form-label lf-text-label';
    statusLabel.id = 'wo-reply-status-label';
    statusLabel.textContent = '這次的結論';
    const statusGroup = document.createElement('div');
    statusGroup.id = 'wo-reply-status';
    statusGroup.className = 'lf-handling__chips mb-3';
    statusGroup.setAttribute('role', 'group');
    statusGroup.setAttribute('aria-labelledby', 'wo-reply-status-label');
    let selectedStatus = initialStatus && STATUS_OPTIONS.some(option => option.value === initialStatus) ? initialStatus : null;
    // 選到不處理類時說明後果：這是處理人單方面的決定，之後不會再派給任何人（管理者代為結案才有「是否停派」可選）
    const noFixNote = statusNote('warning', noFixConsequenceText({ multiHosts: multiTarget, multiIssues, releases: dismissalReleases }));
    reveal(noFixNote, false);
    noFixNote.id = 'wo-reply-no-fix-note';
    form.append(statusLabel, statusGroup);
    // 「其餘 N 台一起設為…（選填）」：部分主機＋結案類結論時才出現，內容見 syncRest 一帶
    const restBox = document.createElement('div');
    restBox.id = 'wo-reply-rest';
    restBox.className = 'mb-3 d-none';

    const noteHead = document.createElement('div');
    noteHead.className = 'd-flex align-items-end justify-content-between gap-2';
    const noteLabel = document.createElement('label');
    noteLabel.className = 'form-label lf-text-label';
    noteLabel.textContent = '處理說明';
    noteLabel.htmlFor = 'wo-reply-note';
    // 單被改派（403）後說明留在草稿：給一顆複製鈕，貼給新處理人或另開單用
    const copyNoteBtn = makeButton('複製說明', { onClick: copyNote });
    copyNoteBtn.classList.add('d-none', 'mb-1');
    copyNoteBtn.id = 'wo-reply-copy-note';
    noteHead.append(noteLabel, copyNoteBtn);
    const noteInput = document.createElement('textarea');
    noteInput.id = 'wo-reply-note';
    noteInput.className = 'form-control form-control-sm';
    noteInput.rows = 3;
    form.append(noteHead);
    // 下一張：說明預設清空，上一張的說明改成一鍵帶入（不同單的說明不一定能照抄）
    let previousNoteLink = null;
    if (previousNote) {
        previousNoteLink = makeButton('帶入上一張的說明');
        previousNoteLink.classList.add('mb-1', 'd-block');
        previousNoteLink.dataset.lfEdits = '';
        form.appendChild(previousNoteLink);
    }
    form.appendChild(noteInput);
    // 必填說明欄的即時錯誤（狀態切換時一併更新標示）；aria-live 讓讀屏軟體念出錯誤。
    // 交給編輯器放在尾區之後（[說明欄, 尾區, 錯誤訊息]）
    const noteError = document.createElement('div');
    noteError.className = 'invalid-feedback d-block';
    noteError.setAttribute('aria-live', 'polite');
    const noteEditor = attachNoteEditor(noteInput, {
        draftKey: `wo-reply:${draftKey}`,
        ai: { context: () => aiContext },
        reuse: { issueKey: () => reuseIssueKey },
        phrases: true,
        errorEl: noteError
    });
    noteInput.addEventListener('input', () => {
        if (noteInput.value.trim()) clearFieldError(noteInput);
    });
    // 一直佔一行（只切看不看得到），換結論時下面的內容不上下跳
    const escalatedHint = document.createElement('div');
    escalatedHint.className = 'form-text mb-3 invisible';
    escalatedHint.textContent = ESCALATED_NOTE_HINT;
    form.appendChild(escalatedHint);
    function syncNoteField() {
        const meta = statusMeta(selectedStatus);
        noteLabel.textContent = meta ? meta.noteLabel : '處理說明';
        escalatedHint.classList.toggle('invisible', selectedStatus !== 'escalated');
        clearFieldError(noteInput);
    }
    if (previousNoteLink) {
        previousNoteLink.addEventListener('click', () => noteEditor.setValue(previousNote));
    }

    // 處理中的預計完成日／觀察中的觀察至日期共用同一個欄位（後端同一個 DueDate）
    const dueLabel = document.createElement('label');
    dueLabel.className = 'form-label lf-text-label';
    dueLabel.textContent = '預計完成日／觀察至';
    dueLabel.htmlFor = 'wo-reply-due';
    const dueInput = document.createElement('input');
    dueInput.id = 'wo-reply-due';
    dueInput.type = 'date';
    dueInput.min = todayLocal();   // 不可早於今天（本機日期；bindPastDateCheck 仍負責手打的情況）
    const dueMaxDate = new Date();
    dueMaxDate.setDate(dueMaxDate.getDate() + MAX_DUE_DATE_DAYS);
    const dueMax = toLocalDateString(dueMaxDate);
    dueInput.max = dueMax;   // 後端最多只收今天起 90 天內；手打超過的情況在送出前擋下
    dueInput.className = 'form-control form-control-sm mb-2';
    const dueError = document.createElement('div');
    dueError.className = 'invalid-feedback d-block';
    dueError.setAttribute('aria-live', 'polite');
    // 觀察中的快捷：3／7／14 日（今天＋N 天，與風險日處理面板一致）
    const quickRow = document.createElement('div');
    quickRow.className = 'd-flex gap-2 mb-2';
    quickRow.id = 'wo-reply-due-quick';
    quickRow.dataset.lfEdits = '';
    for (const days of OBSERVE_QUICK_DAYS) {
        quickRow.appendChild(makeButton(`${days} 日`, {
            onClick: () => {
                dueInput.value = dateAfterDays(days);
                dueAutofilled = false;
                dueCheck.validate();
            }
        }));
    }
    // 跟著結論走的互斥欄位疊在同一格：換結論時下面的內容與頁尾不動。快捷鈕放在日期欄下面，日期欄的位置固定
    const dueBox = document.createElement('div');
    dueBox.id = 'wo-reply-due-box';
    dueBox.append(dueLabel, dueInput, quickRow, dueError);
    const stackEmpty = document.createElement('p');
    stackEmpty.className = 'lf-text-meta mb-0';
    stackEmpty.textContent = NO_CONDITION_FIELDS_TEXT;
    const stack = document.createElement('div');
    stack.className = 'lf-stack mb-3';
    stack.append(stackEmpty, dueBox, noFixNote);
    form.append(restBox, stack);

    const needsDue = () => selectedStatus === 'in_progress' || selectedStatus === 'observing';
    // 預計完成日不可早於今天：change／blur 即時檢查，送出前再檢查一次（後端另有同一條防線）
    const dueCheck = bindPastDateCheck(dueInput, dueError, { message: '預計完成日不可早於今天', isActive: needsDue });
    // 選到觀察中時自動填入預設 7 日；使用者沒動過就換到別的結論時收回，不把觀察日期帶進「處理中」
    let dueAutofilled = false;
    dueInput.addEventListener('input', () => { dueAutofilled = false; });
    function syncDueVisibility() {
        reveal(dueBox, needsDue());
        // 還沒選結論時那一格不寫字（下面另有「請選擇這次的結論」）
        reveal(stackEmpty, !!selectedStatus && !needsDue() && !isNoFixClosure(selectedStatus));
        // 只切看不看得到：快捷鈕佔的那一行一直在，日期欄的那一塊高度不變
        quickRow.classList.toggle('invisible', selectedStatus !== 'observing');
        if (selectedStatus === 'observing' && !dueInput.value) {
            dueInput.value = dateAfterDays(OBSERVE_DEFAULT_DAYS);
            dueAutofilled = true;
        } else if (selectedStatus !== 'observing' && dueAutofilled) {
            dueInput.value = '';
            dueAutofilled = false;
        }
        dueCheck.validate();
    }

    // ── 其餘 N 台一起設為…（選填）：只回覆部分主機、結論是結案類時，同一張表單順便設定沒勾選的其餘主機 ──
    // 其餘的結論可選與現行「其餘 N 台」第二步相同的全部結論；說明欄沿用同一份處理說明（不另開一欄：
    // 批次處理的兩部分通常是同一件事，各寫一次反而容易漏填；上報、不處理等必填說明的結論也靠這一份），日期另設。
    let restStatus = null;
    const restLabel = document.createElement('div');
    restLabel.className = 'form-label lf-text-label';
    restLabel.id = 'wo-reply-rest-label';
    const restGroup = document.createElement('div');
    restGroup.id = 'wo-reply-rest-status';
    restGroup.className = 'lf-handling__chips mb-2';
    restGroup.setAttribute('role', 'group');
    restGroup.setAttribute('aria-labelledby', 'wo-reply-rest-label');
    const restDueLabel = document.createElement('label');
    restDueLabel.className = 'form-label lf-text-label d-none';
    restDueLabel.textContent = '其餘的預計完成日／觀察至';
    restDueLabel.htmlFor = 'wo-reply-rest-due';
    const restDueInput = document.createElement('input');
    restDueInput.id = 'wo-reply-rest-due';
    restDueInput.type = 'date';
    restDueInput.min = todayLocal();
    restDueInput.max = dueMax;
    restDueInput.className = 'form-control form-control-sm mb-2 d-none';
    const restDueError = document.createElement('div');
    restDueError.className = 'invalid-feedback d-block';
    restDueError.setAttribute('aria-live', 'polite');
    const restQuickRow = document.createElement('div');
    restQuickRow.className = 'd-flex gap-2 mb-2 d-none';
    restQuickRow.id = 'wo-reply-rest-due-quick';
    restQuickRow.dataset.lfEdits = '';
    const restNeedsDue = () => restStatus === 'in_progress' || restStatus === 'observing';
    const restDueCheck = bindPastDateCheck(restDueInput, restDueError, { message: '預計完成日不可早於今天', isActive: restNeedsDue });
    let restDueAutofilled = false;
    restDueInput.addEventListener('input', () => { restDueAutofilled = false; });
    // 快捷鈕只在其餘選了觀察中時才建（不選時不在 DOM 內，不與主結論的快捷鈕搶同名按鈕）
    const restQuickButtons = () => OBSERVE_QUICK_DAYS.map(days => makeButton(`${days} 日`, {
        onClick: () => {
            restDueInput.value = dateAfterDays(days);
            restDueAutofilled = false;
            restDueCheck.validate();
        }
    }));
    // 其餘選到不處理類時同樣說明後果（與主結論同一句；其餘台數多於 1 台才用複數說法）
    const restNoFixNote = statusNote('warning', noFixConsequenceText({ multiHosts: true, releases: dismissalReleases }));
    restNoFixNote.classList.add('mb-2', 'd-none');
    restNoFixNote.id = 'wo-reply-rest-no-fix-note';
    // 跟著其餘結論走的欄位一次換完（core/motion.js 的 swap）。快捷鈕放在日期欄下面，和主結論那一組同一個順序
    const restFields = document.createElement('div');
    restFields.className = 'lf-swap';
    restFields.append(restNoFixNote, restDueLabel, restDueInput, restQuickRow, restDueError);
    restBox.append(restLabel, restGroup, restFields);

    function syncRestNoFix() {
        const show = isNoFixClosure(restStatus);
        const rest = restTarget();
        if (show) restNoFixNote.textContent = noFixConsequenceText({ multiHosts: (rest.hosts ?? rest.cases) > 1, releases: dismissalReleases });
        reveal(restNoFixNote, show);
    }

    const syncRestDue = () => swap(restFields, applyRestDue);

    function applyRestDue() {
        reveal(restDueLabel, restNeedsDue());
        reveal(restDueInput, restNeedsDue());
        reveal(restQuickRow, restStatus === 'observing');
        if (restStatus === 'observing') {
            if (restQuickRow.children.length === 0) restQuickRow.append(...restQuickButtons());
        } else {
            restQuickRow.replaceChildren();
        }
        syncRestNoFix();
        if (restStatus === 'observing' && !restDueInput.value) {
            restDueInput.value = dateAfterDays(OBSERVE_DEFAULT_DAYS);
            restDueAutofilled = true;
        } else if (restStatus !== 'observing' && restDueAutofilled) {
            restDueInput.value = '';
            restDueAutofilled = false;
        }
        restDueCheck.validate();
    }

    function renderRestChips() {
        renderChips(restGroup, {
            items: STATUS_OPTIONS.map(option => ({ value: option.value, label: option.shortLabel, title: option.label, ariaLabel: option.label })),
            attr: 'restStatus',
            activeValues: [restStatus],
            multi: true,   // 可再點一次取消（選填）；單選由這裡重畫維持
            onToggle: (value, nowActive) => {
                restStatus = nowActive ? value : null;
                renderRestChips();
                // 重畫後原本那顆鈕已不在文件裡，把焦點放回同一個選項
                Array.from(restGroup.children).find(node => node.dataset?.restStatus === value)?.focus?.();
                syncRestDue();
                syncSubmitState();
            }
        });
    }

    /** 部分主機模式目前勾選的台數與件數 */
    function pickedScope() {
        return { hosts: distinctHosts([...picker.selected.values()]), cases: picker.selected.size };
    }

    /** 沒勾選的其餘：件數由面板總數推得；台數在每台一個問題時等於件數，否則是伺服器回報的（還沒回來是 null） */
    function restTarget() {
        const count = restCaseCount();
        return { hosts: oneEach ? count : fetchedRestHosts, cases: count };
    }

    function restText() {
        const { hosts, cases: count } = restTarget();
        return hosts === null ? `${count} 件` : scopeCountText(hosts, count);
    }

    /** 每台不只一個問題時，勾選變動就向伺服器問一次其餘台數；晚回來的舊答案丟掉 */
    async function queryRestHosts() {
        const ids = picker.selectedIds();
        const key = [...ids].sort().join(',');
        if (key === restQueryKey) return;
        restQueryKey = key;
        fetchedRestHosts = null;
        let scope;
        try { scope = await followUp.restScope(ids); } catch { return; }
        if (key !== restQueryKey) return;
        fetchedRestHosts = scope.hosts;
        syncRest();
        syncSubmitState();
    }

    /** 沒勾選的其餘件數：面板還沒取得進行中總件數、或不在部分主機模式時為 0（這段不出現，維持現行的兩段式） */
    function restCaseCount() {
        if (mode !== 'whole' || !picking || !picker || !followUp) return 0;
        const total = picker.activeTotal();
        return total === null ? 0 : Math.max(0, total - picker.selected.size);
    }

    /** 這段只在部分主機＋結案類結論＋其餘至少 1 台時出現；收起時一併清掉已選的其餘結論，避免藏著的選擇被送出 */
    function syncRest() {
        const show = !!statusMeta(selectedStatus)?.closed && restCaseCount() > 0;
        reveal(restBox, show);
        if (!show) {
            restStatus = null;
            restGroup.replaceChildren();
        } else {
            if (!oneEach) queryRestHosts();
            restLabel.textContent = `其餘 ${restText()}一起設為…（選填）`;
            renderRestChips();
        }
        syncRestDue();
    }

    // 沒選結論不能送出：按鈕停用並說明原因；處理中不結案，按鈕文字直說
    // 提示行放在頁尾、按鈕上方，內文再長也看得到；槽固定一行高，選了結論、提示收起後按鈕不位移（快速點「送出」不落空）
    const statusRequiredHint = document.createElement('div');
    statusRequiredHint.className = 'lf-hint';
    statusRequiredHint.id = 'wo-reply-status-required';
    statusRequiredHint.setAttribute('aria-live', 'polite');
    statusRequiredHint.textContent = '請選擇這次的結論';
    const statusRequiredSlot = document.createElement('div');
    statusRequiredSlot.className = 'lf-hint-slot';
    statusRequiredSlot.id = 'wo-reply-status-required-slot';
    statusRequiredSlot.appendChild(statusRequiredHint);

    // 送出類按鈕放在彈窗頁尾（showDetailModal 的 actions），以 form 屬性關聯表單
    const formId = `wo-reply-form-${Math.random().toString(36).slice(2, 10)}`;
    form.id = formId;
    const submitBtn = makeButton('送出', { variant: 'primary', size: null, type: 'submit' });
    submitBtn.classList.add('lf-reply-submit');   // 固定最小寬度：文字變長不推開旁邊的「關閉」
    submitBtn.setAttribute('form', formId);

    let nextBtn = null;
    if (onNext) {
        nextBtn = makeButton('送出並回覆下一張', { variant: 'outline-secondary', size: null });
        nextBtn.addEventListener('click', () => send(nextBtn, true));
    }

    function syncSubmitState() {
        // 送出中不動按鈕（改字會蓋掉忙碌文字、改 disabled 會放開再送一次）；回應回來時各出口會重新同步
        if ([submitBtn, nextBtn].some(btn => btn?.dataset.lfBusy === '1')) return;
        const noStatus = !selectedStatus;
        const noHosts = !noStatus && picking && picker.selected.size === 0;
        const missing = noStatus || noHosts;
        submitBtn.disabled = missing;
        if (nextBtn) nextBtn.disabled = missing;
        statusRequiredHint.textContent = noHosts ? '請勾選要回覆的主機' : '請選擇這次的結論';
        statusRequiredHint.classList.toggle('d-none', !missing);
        // 結案類結論在鈕上寫出這次要結案幾台，送出前看得到
        submitBtn.textContent = !missing && statusMeta(selectedStatus).closed ? `結案 ${closingCountText()}`
            : selectedStatus === 'in_progress' ? '更新為處理中（不結案）' : '送出';
    }

    function closingCountText() {
        if (remainingText) return remainingText;
        if (mode === 'rest') return scopeCountText(remainingScope.hosts, remainingScope.cases);
        if (picking) {
            const picked = pickedScope();
            if (!statusMeta(restStatus)?.closed) return scopeCountText(picked.hosts, picked.cases);
            // 勾選的加其餘的就是整個對象
            const total = picked.cases + restCaseCount();
            return scopeCountText(oneEach ? total : aiContext.hostCount, total);
        }
        return issueCount ? `${issueCount} 個問題` : scopeCountText(aiContext.hostCount, cases);
    }

    /** 結論變動（點選、方向鍵、初始值）後同步所有跟著結論走的欄位與按鈕 */
    function onStatusChanged() {
        reveal(noFixNote, isNoFixClosure(selectedStatus));
        syncNoteField();
        syncDueVisibility();
        syncRest();
        syncSubmitState();
    }

    function renderStatusChips() {
        renderChips(statusGroup, {
            items: STATUS_OPTIONS.map(option => ({ value: option.value, label: option.shortLabel, title: option.label, ariaLabel: option.label })),
            attr: 'status',
            activeValues: [selectedStatus],
            multi: false,
            onToggle: value => {
                selectedStatus = value;
                onStatusChanged();
            }
        });
    }
    renderStatusChips();
    onStatusChanged();

    /** 以程式選定結論（復發建議用）：與點結論按鈕同一條同步路徑 */
    function chooseStatus(value) {
        selectedStatus = value;
        renderStatusChips();
        onStatusChanged();
    }
    if (suggestRow) {
        const addSuggestion = (id, label, onPick) => {
            const btn = makeButton(label, { onClick: onPick });
            btn.id = id;
            suggestRow.appendChild(btn);
        };
        addSuggestion('wo-reply-suggest-progress', '還在處理（設預計完成日）', () => {
            chooseStatus('in_progress');
            dueInput.focus();
        });
        addSuggestion('wo-reply-suggest-observe', `觀察 ${OBSERVE_DEFAULT_DAYS} 日`, () => {
            chooseStatus('observing');
            dueInput.value = dateAfterDays(OBSERVE_DEFAULT_DAYS);
            dueAutofilled = false;
            dueCheck.validate();
        });
        // 「上報管理者」是既有結論（目錄裡的 escalated，必填說明）：預填一句，已經寫了說明就不覆蓋
        addSuggestion('wo-reply-suggest-escalate', '請管理員評估調整規則或靜音', () => {
            chooseStatus('escalated');
            if (!noteInput.value.trim()) noteEditor.setValue(RECURRENCE_ESCALATE_NOTE);
        });
    }

    // 方向鍵在結論按鈕群組內切換選取（左／上＝前一個、右／下＝後一個，頭尾相接）
    statusGroup.addEventListener('keydown', event => {
        const step = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[event.key];
        if (!step) return;
        event.preventDefault();
        const chips = Array.from(statusGroup.querySelectorAll('.lf-chip'));
        if (chips.length === 0) return;
        const current = chips.findIndex(chip => chip.classList.contains('active'));
        const from = current >= 0 ? current : (step > 0 ? -1 : 0);
        const target = chips[(from + step + chips.length) % chips.length];
        target.click();
        target.focus();
    });

    // Ctrl／⌘＋Enter 在說明欄內送出（輸入法組字中的 Enter 不算）；沒選結論時與按鈕一樣不動作
    noteInput.addEventListener('keydown', event => {
        if (event.key !== 'Enter' || !(event.ctrlKey || event.metaKey) || event.isComposing) return;
        event.preventDefault();
        if (submitBtn.disabled) return;
        send(submitBtn, false);
    });

    form.addEventListener('submit', event => {
        event.preventDefault();
        if (submitBtn.disabled) return;
        send(submitBtn, false);
    });

    /** 顯示常駐的被拒訊息；withCopy＝403（單已改派）時同時提供「複製說明」 */
    function showRejection(message, withCopy) {
        const dismiss = makeButton('關閉訊息', {
            onClick: () => {
                reveal(rejectBox, false);
                rejectBox.replaceChildren();
            }
        });
        dismiss.classList.add('mt-2');
        rejectBox.replaceChildren(statusNote('error', message), dismiss);
        reveal(rejectBox, true);
        copyNoteBtn.classList.toggle('d-none', !withCopy);
    }

    /** 複製說明欄：navigator.clipboard 不可用或被拒時，改選取文字讓使用者自己複製 */
    async function copyNote() {
        const result = await copyText(noteInput.value);
        if (result.ok) {
            toast('已複製說明', 'success');
            return;
        }
        noteInput.focus();
        noteInput.select?.();
        toast(result.reason || '無法自動複製，已選取文字，請自行複製', 'warning');
    }

    /** 送出失敗：400／403 是「被拒」（單已結案、成員已非進行中、單已改派），常駐顯示並通知呼叫端重新載入；其餘 API 錯誤補 toast */
    async function handleFailure(error, sameOpening, failedLabel = title) {
        sameOpening.done();   // 回應已回來：之後關閉照常詢問
        const status = error?.status;
        if (!sameOpening()) {
            // 視窗已經關掉：清單照樣更新，訊息改用通知（說明草稿有保留，不說「內容沒有保留」）
            let better;
            if (status === 400 || status === 403) {
                try { better = await onRejected?.(error); } catch { better = undefined; }
            }
            const shown = typeof better === 'string' && better ? { name: error.name, message: better } : error;
            reportSaveFailure(shown, sameOpening, failedLabel, { form: false });
            return;
        }
        if (status === 400 || status === 403) {
            // 被拒後常要先關窗處理（取消勾選、重新整理）：一律提供複製說明
            const withCopy = true;
            showRejection(error.message || '這次回覆被拒絕', withCopy);
            let better;
            // 部分主機模式：勾選的成員可能已非進行中，面板清單與勾選以伺服器現況重整（已選台數跟著更新）
            const refreshed = picking && picker ? picker.refresh().catch(() => { }) : null;
            try { better = await onRejected?.(error); } catch { better = undefined; }
            await refreshed;
            if (typeof better === 'string' && better) showRejection(better, withCopy);
            return;
        }
        if (error?.remainingText) {
            remainingText = error.remainingText;
            syncHint();
            syncRecurrence();
            syncSubmitState();
        }
        // 有數字狀態碼的是 api.js 的錯誤（回覆請求靜音，訊息在這裡出）；沒有的（例如部分失敗的 partial）呼叫端已自己出過訊息
        if (typeof status === 'number') toast(error.message || '送出失敗，請再試一次', 'danger');
    }

    /**
     * 部分回覆結案後的第二步：同一個彈窗改問「其餘 N 台要一起設為…」，結論重選、說明清空，以 caseIds 為空送出。
     * preset＝同表單設定其餘時第二次送出失敗，帶回使用者選的其餘結論、日期與說明，讓人直接再送一次。
     */
    function enterRestMode(scope, preset) {
        mode = 'rest';
        remainingScope = scope;
        picking = false;
        picker?.element.classList.add('d-none');
        pickToggle.classList.add('d-none');
        pickToggle.classList.remove('d-inline-block');
        reveal(rejectBox, false);
        rejectBox.replaceChildren();
        // 復發主機數是原對象的數字，不適用於「其餘」：mode 先設成 rest，syncRecurrence 會把提示與建議收起
        syncRecurrence();
        statusLabel.textContent = `其餘 ${scopeCountText(scope.hosts, scope.cases)}要一起設為…`;
        selectedStatus = preset?.status ?? null;
        if (preset?.dueDate) {
            dueInput.value = preset.dueDate;   // 先放日期：onStatusChanged 看到已有值就不再帶預設
            dueAutofilled = false;
        }
        renderStatusChips();
        noteEditor.setValue(preset?.note ?? '');
        // 帶回失敗的內容時草稿留著：關閉保護說「草稿已保留」，重開要拿得回來
        if (!preset) noteEditor.clearDraft();
        // 上一步已寫入、這一步還沒填：不必問要不要放棄。帶回失敗的內容（preset）時仍有沒送出的東西，照問
        if (!preset) clearModalGuard(modal.element);
        syncHint();
        onStatusChanged();
        // 剛按的送出鈕在上一行停用，焦點會掉出視窗、Esc 沒反應：放到這一步要選的結論上
        (statusGroup.querySelector('.lf-chip.active') ?? statusGroup.querySelector('.lf-chip'))?.focus();
    }

    /** 驗證→送出→關閉；goNext＝成功後接著開下一張（失敗或必填沒過都停在原彈窗） */
    async function send(button, goNext) {
        if (!selectedStatus) return;
        // 必填說明由目錄決定（不處理、無法處理）：管理員收到上報通知要據此決定結案或改派。
        // 送出前把所有錯誤一次標出來，focus 到第一個錯誤欄位
        const meta = statusMeta(selectedStatus);
        const errors = [];
        if (meta?.noteRequired && !noteInput.value.trim()) {
            const reasonText = meta.noteLabel.replace(/（.*）$/, '');
            setFieldError(noteInput, `標記為「${meta.shortLabel}」時請填寫${reasonText}`, { feedback: noteError });
            errors.push(noteInput);
        } else if (!noteInput.checkValidity()) {
            setFieldError(noteInput, noteInput.validationMessage, { feedback: noteError });   // 超過字數上限（attachNoteEditor 設的）
            errors.push(noteInput);
        }
        if (!dueCheck.validate()) errors.push(dueInput);
        else if (needsDue() && dueInput.value > dueMax) {
            setFieldError(dueInput, `預計完成日最多只能設在 ${MAX_DUE_DATE_DAYS} 天內`, { feedback: dueError });
            errors.push(dueInput);
        }
        if (selectedStatus === 'observing' && !dueInput.value) {
            setFieldError(dueInput, '標記為「觀察中」時請指定觀察至日期', { feedback: dueError });
            errors.push(dueInput);
        }
        // 其餘的結論（同表單設定其餘）：說明沿用同一欄，必填規則與日期驗證和主結論相同
        const restMeta = restStatus ? statusMeta(restStatus) : null;
        if (restMeta?.noteRequired && !noteInput.value.trim() && !errors.includes(noteInput)) {
            const reasonText = restMeta.noteLabel.replace(/（.*）$/, '');
            setFieldError(noteInput, `其餘設為「${restMeta.shortLabel}」時請填寫${reasonText}`, { feedback: noteError });
            errors.push(noteInput);
        }
        if (restStatus) {
            if (!restDueCheck.validate()) errors.push(restDueInput);
            else if (restNeedsDue() && restDueInput.value > dueMax) {
                setFieldError(restDueInput, `預計完成日最多只能設在 ${MAX_DUE_DATE_DAYS} 天內`, { feedback: restDueError });
                errors.push(restDueInput);
            }
            if (restStatus === 'observing' && !restDueInput.value) {
                setFieldError(restDueInput, '標記為「觀察中」時請指定觀察至日期', { feedback: restDueError });
                errors.push(restDueInput);
            }
        }
        if (errors.length > 0) {
            errors[0].focus();
            return;
        }

        const payload = {
            status: selectedStatus,
            note: noteInput.value.trim() || null,
            dueDate: dueInput.value || null
        };
        // 同表單設定其餘：只有部分主機模式、選了其餘結論才有（syncRest 在其他情況已把它清掉）
        const restPayload = restStatus && mode === 'whole' && picking
            ? { status: restStatus, note: payload.note, dueDate: restNeedsDue() ? (restDueInput.value || null) : null }
            : null;
        const restBeforeSubmit = restPayload ? restTarget() : null;
        const restore = withBusy(button, '送出中', modal.element);
        const sameOpening = holdOpening(modal.element);
        submitBtn.disabled = true;
        if (nextBtn) nextBtn.disabled = true;
        // 部分主機回覆（勾選或呼叫端指定）且結論是結案類：成功後單若還有進行中主機，改問「其餘 N 台」
        const partial = mode === 'whole' && (picking || partialTarget);
        let result;
        let restRemaining = 0;   // 「送出並回覆下一張」搭配部分主機結案時，這張單還剩的進行中台數
        try {
            result = mode === 'rest'
                ? await followUp.submitRest(payload)
                : await submit(payload, picking ? picker.selectedIds() : undefined, restPayload ? { batch: true } : undefined);
        } catch (error) {
            restore();
            syncSubmitState();
            button.focus?.();   // 送出時按鈕被停用，焦點掉到頁面上，Esc 就沒有作用
            await handleFailure(error, sameOpening);
            return;
        }

        // 其餘那一段還沒送成之前草稿先留著：視窗已關又失敗時，重開要拿得回說明
        if (!restPayload) noteEditor.clearDraft();
        if (restPayload) {
            if (result?.workOrderClosed) {
                noteEditor.clearDraft();
                toastReplyResult(result, payload);   // 勾選的這批已讓整張單結案，沒有其餘可送
            } else {
                let restResult;
                try {
                    restResult = await followUp.submitRest(restPayload, { batch: true });
                } catch (error) {
                    // 第一部分已寫入：先交代並更新畫面，再切到「其餘」第二步保留使用者選的結論，讓人直接重送
                    restore();
                    toastReplyResult(result, payload);
                    onApplied?.();
                    let remaining = null;
                    try { remaining = await followUp.remaining(result); } catch { /* 查不到就用送出前算的其餘 */ }
                    const rest = remaining?.cases > 0 ? remaining
                        : { hosts: restBeforeSubmit.hosts ?? restBeforeSubmit.cases, cases: restBeforeSubmit.cases };
                    if (sameOpening()) enterRestMode(rest, { ...restPayload });
                    // 第一部分已經說過成功：視窗關掉時，失敗通知要講明是其餘那幾台
                    await handleFailure(error, sameOpening, `${title}：其餘 ${scopeCountText(rest.hosts, rest.cases)}設定`);
                    return;
                }
                noteEditor.clearDraft();
                toastReplyBoth(result, payload, restResult, restPayload);
            }
        } else if (partial && followUp && statusMeta(payload.status)?.closed && !result?.workOrderClosed) {
            let remaining = null;
            try { remaining = await followUp.remaining(result); } catch { /* 查不到就不問其餘 */ }
            if (remaining?.cases > 0 && goNext) {
                // 「送出並回覆下一張」不停下來問其餘：交代還剩幾台，並讓呼叫端知道這張單還沒處理完（不標成已處理）
                restRemaining = remaining.cases;
                toast(`其餘 ${scopeCountText(remaining.hosts, remaining.cases)}尚未處理，這張單之後還會再出現`, 'info');
            } else if (remaining?.cases > 0 && !sameOpening()) {
                restRemaining = remaining.cases;
                toast(`其餘 ${scopeCountText(remaining.hosts, remaining.cases)}尚未處理`, 'info');
            } else if (remaining?.cases > 0) {
                sameOpening.done();
                restore();
                onApplied?.();   // 剛回覆的那幾台先更新到畫面；彈窗留著等「其餘」的決定
                enterRestMode(remaining);
                return;
            }
        }
        // 下一張等這個彈窗完全關閉才開：兩個 modal 的淡出／淡入交疊時，前一個收尾會拿掉頁面的捲動鎖定
        // 使用者已經自己關掉就不接著開下一張
        if (sameOpening()) {
            if (goNext) modal.element.addEventListener('hidden.bs.modal', () => onNext(payload), { once: true });
            modal.close();
        }
        sameOpening.done();
        onApplied?.(restRemaining > 0 ? { restRemaining } : undefined);
    }

    body.appendChild(form);
    modal = showDetailModal({ title, body, actions: [statusRequiredSlot, nextBtn, submitBtn] });

    // 關閉保護由 core/modal-guard.js 全站處理；草稿一律保留
    modal.element.dataset.lfGuardNote = '說明的草稿已自動保留，下次打開同一張單會還原；結論要重選。';
}

/**
 * 交辦單成員端點的網址（交辦單頁、我的交辦展開列、回覆彈窗的主機面板共用）。
 * hostNames＝主機名篩選（完全相符、不分大小寫），以重複的 hostName 參數送出；null／空陣列＝不篩選。
 */
export function orderMembersUrl(workOrderId, { status = 'all', page = 1, pageSize = 50, hostNames = null } = {}) {
    const params = new URLSearchParams({ status, page: String(page), pageSize: String(pageSize) });
    for (const name of hostNames ?? []) params.append('hostName', name);
    return `/api/work-orders/${workOrderId}/members?${params}`;
}

/** 這張單目前還有幾台、幾件進行中（含停用主機上的）：部分回覆結案後決定要不要問「其餘」 */
export async function remainingActiveScope(workOrderId) {
    const detail = await api.get(`/api/work-orders/${workOrderId}`, { silent: true });
    return { hosts: detail?.replyableHosts ?? 0, cases: replyableCount(detail?.counts) };
}

/** 指定單的進行中對象（扣掉 excludeCaseIds）幾台、幾件；台數跨單去重，只有伺服器算得出 */
export function replyScope(workOrderIds, excludeCaseIds = [], options) {
    return api.post('/api/work-orders/reply-scope', { workOrderIds, excludeCaseIds }, options);
}

/** 不重複主機數（主機名不分大小寫） */
export function distinctHosts(items) {
    return new Set(items.map(item => String(item.hostName ?? item.hostId ?? item.caseId).toUpperCase())).size;
}

/** 「選取的 3 台主機」；台與件不同時兩個數字放在括號裡：「選取的主機（3 台、5 件）」 */
export function hostsPhrase(prefix, { hosts, cases }, noun = '主機') {
    return hosts === cases ? `${prefix} ${hosts} 台${noun}` : `${prefix}${noun}（${scopeCountText(hosts, cases)}）`;
}

/**
 * 回覆被拒後的說明：403＝這張單已改派，重新讀單取得新處理人名稱（讀不到——例如原處理人已無權檢視——就不指名）；
 * 其餘狀態碼回 undefined，沿用伺服器訊息。給單張交辦單的呼叫端用（reply-many 涵蓋多張單，不指名）。
 */
export async function describeReplyRejection(error, workOrderId) {
    if (error?.status !== 403) return undefined;
    let handlerName = null;
    try {
        const detail = await api.get(`/api/work-orders/${workOrderId}`, { silent: true });
        handlerName = detail?.handlerName || null;
    } catch {
        // 讀單失敗：退回不指名的說法
    }
    return `這張單剛改派給 ${handlerName || '其他處理人'}，你的說明仍保留在草稿`;
}

/** 回覆多張交辦單的草稿識別：單號排序後以逗號連接，同一批單不論勾選順序都對到同一份草稿 */
export function workOrdersDraftKey(workOrderIds) {
    return `orders:${[...workOrderIds].sort((a, b) => a - b).join(',')}`;
}

/**
 * 單張交辦單回覆的草稿識別：caseIds 為空＝整單（全部進行中主機）；指定成員時以字串排序，
 * 同一批成員不論勾選順序都對到同一份草稿（caseId 是 GUID 字串，不能用數值相減排序）。
 */
export function caseIdsDraftKey(workOrderId, caseIds) {
    return caseIds.length > 0
        ? `order:${workOrderId}:cases:${[...caseIds].map(String).sort().join(',')}`
        : `order:${workOrderId}:all`;
}

/** 觀察至日期顯示成月-日（「12-01」）；後端與表單都是 YYYY-MM-DD */
function monthDay(dueDate) {
    return dueDate ? String(dueDate).slice(5) : '';
}

/**
 * 回覆成功訊息的「結論」部分——三個呼叫端（我的交辦、交辦單頁、依問題視角）共用這一支，
 * 不各寫一份：結案類寫出結論名稱、處理中說明「目前為處理中，說明已更新」、觀察中帶到期日、上報說明已通知管理者。
 * scope＝涵蓋範圍文字（「20 台」「3 張單共 40 台、200 件」）；沒有 payload（取不到結論）時退回最簡說法。
 */
export function replyOutcomeText(payload, scope, notifiedAdmins) {
    const meta = statusMeta(payload?.status);
    if (!meta) return `已回覆 ${scope}`;
    if (meta.closed) return `已回覆 ${scope}為${meta.shortLabel}`;
    if (meta.value === 'observing') {
        const until = monthDay(payload.dueDate);
        return `${scope}改為觀察中${until ? `，至 ${until}` : ''}`;
    }
    if (meta.value === 'escalated') return `${scope}已上報管理者${escalationNotifyText(notifiedAdmins)}`;
    return `${scope}目前為${meta.shortLabel}，說明已更新`;   // 回應沒有原狀態：這句不論原本是什麼狀態都成立
}

/**
 * 上報後的通知交代：後端帶「會收到通知的管理員數」。N＞0 寫明人數；0 寫明沒有可通知的人、已列入交辦總覽提醒；
 * 沒帶（null／undefined，例如這些成員原本就已上報而不重複通知）不多說。
 */
function escalationNotifyText(notifiedAdmins) {
    if (!Number.isInteger(notifiedAdmins) || notifiedAdmins < 0) return '';
    return notifiedAdmins > 0
        ? `，已通知 ${notifiedAdmins} 位管理員`
        : '，目前沒有可通知的管理員，已列入交辦總覽提醒';
}

/** 連著回覆好幾張時通知會疊在一起，每一則都要看得出是哪一張 */
const orderPrefix = result => result?.workOrderId ? `#${result.workOrderId}：` : '';

/**
 * 同表單先回覆勾選的主機、再設定其餘（兩次請求都成功）的合併成功訊息：一則寫出兩部分各幾台與結論，
 * 逐日同步的提示只出一次。呼叫端在 { batch: true } 時不自己出訊息，交給這支。
 */
export function toastReplyBoth(first, firstPayload, rest, restPayload) {
    const closed = first?.workOrderClosed || rest?.workOrderClosed ? '，整張單已結案' : '';
    const part = (result, payload) => replyOutcomeText(payload, scopeCountText(result?.hosts ?? 0, result?.cases ?? 0), result?.escalationNotifiedAdmins);
    toast(`${orderPrefix(first)}${part(first, firstPayload)}；${part(rest, restPayload)}${closed}`, 'success');
    if (first?.daySyncPendingCases > 0 || rest?.daySyncPendingCases > 0) {
        toast('逐日同步在背景進行', 'info');
    }
}

/** 單張交辦單回覆的成功訊息（POST /api/work-orders/{id}/reply 的回應）；payload＝這次送出的 { status, dueDate } */
export function toastReplyResult(result, payload) {
    const closed = result.workOrderClosed ? '，整張單已結案' : '';
    toast(`${orderPrefix(result)}${replyOutcomeText(payload, scopeCountText(result.hosts, result.cases), result.escalationNotifiedAdmins)}${closed}`, 'success');
    if (result.daySyncPendingCases > 0) {
        toast('逐日同步在背景進行', 'info');
    }
}

/**
 * 多張交辦單回覆的結果訊息（POST /api/work-orders/reply-many 的回應）。
 * 寫入中途某張失敗時後端停在那張、回 200：成功的已寫入，改顯示警告交代失敗與未處理。
 */
export function toastReplyManyResult(result, payload) {
    if (result.failedWorkOrderId != null) {
        const notProcessed = result.notProcessed?.length ?? 0;
        toast(`已完成 ${result.succeeded?.length ?? 0} 張；#${result.failedWorkOrderId} 失敗：${result.failureMessage || '未知原因'}；`
            + `尚有 ${notProcessed} 張未處理，已保留勾選可直接重送。`, 'warning');
    } else {
        const closed = result.closedWorkOrders > 0 ? `，其中 ${result.closedWorkOrders} 張結案` : '';
        toast(`${replyOutcomeText(payload, `${result.workOrders} 張單共 ${scopeCountText(result.hosts, result.cases)}`, result.escalationNotifiedAdmins)}${closed}`, 'success');
    }
    if (result.daySyncPendingCases > 0) {
        toast('逐日同步在背景進行', 'info');
    }
}

/**
 * 依問題視角的入口：把「這個問題指派給我的進行中交辦單」全部帶進 reply-many。
 * @param {{source: string, eventId: number}} group 問題（Source＋EventId）
 * @param {() => void} onApplied 套用成功後的重新載入
 */
export async function openIssueStatusReplyModal(group, onApplied) {
    const params = new URLSearchParams({ status: 'active', page: '1', pageSize: '100' });
    if (group.source) params.set('source', group.source);
    if (group.eventId !== null && group.eventId !== undefined) params.set('eventId', String(group.eventId));

    // 呼叫端是 click 監聽（沒有人接這個 Promise），取單失敗要在這裡收掉——
    // api.js 已經出過錯誤 toast，往外擲只會變成 unhandled rejection
    let list;
    try {
        const user = await getCurrentUser();
        list = await api.get(`/api/handlers/${user.userId}/work-orders?${params}`);
    } catch {
        return;
    }

    const orders = list?.items ?? [];
    if (orders.length === 0) {
        toast('這個問題目前沒有指派給您的交辦單', 'info');
        return;
    }

    const workOrderIds = orders.map(order => order.workOrderId);
    let scope;
    try {
        scope = await replyScope(workOrderIds);
    } catch {
        return;
    }

    openWorkOrderReplyModal({
        multiTarget: orders.length > 1 || scope.hosts > 1,
        title: `回覆處理狀態：${group.issueLabel}`,
        targetText: `${orders.length} 張單共 ${scopeCountText(scope.hosts, scope.cases)}`,
        draftKey: workOrdersDraftKey(workOrderIds),
        aiContext: { issueLabel: group.issueLabel, hostCount: scope.hosts },
        cases: scope.cases,
        recurrence: { hosts: orders.reduce((sum, order) => sum + (order.recurrenceHosts ?? 0), 0), unit: orders.length > 1 ? 'orders' : undefined },
        dismissalReleases: orders.every(order => order.dismissalReleases),
        // 依問題視角只有 Source＋EventId、沒有完整簽章（同一事件可能分屬多個簽章），不顯示沿用
        reuseIssueKey: null,
        submit: async payload => {
            const result = await api.post('/api/work-orders/reply-many', { workOrderIds, ...payload }, { silent: true });
            toastReplyManyResult(result, payload);
        },
        // 被拒（單已結案、成員已非進行中、單已改派）：重新載入問題清單，訊息與草稿由彈窗保留
        onRejected: () => onApplied?.(),
        onApplied
    });
}
