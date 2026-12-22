/**
 * 表單輔助：系統推得出的值先帶入。帶入只改畫面，按儲存才生效；
 * 以程式寫值不觸發 input 事件，所以不會被當成「有未儲存變更」。
 */
import { appUrl } from './paths.js';

const PREFILL_NOTE = '系統帶入，可修改';

/** 拿掉欄位上的「系統帶入」標示；重新載入已存值之後先呼叫，再決定要不要帶入 */
export function clearPrefill(input) {
    input.prefillNote?.remove();
    input.prefillNote = null;
    delete input.dataset.prefilled;
}

/**
 * 把 value 帶進欄位並標示。已有值或使用者改過就不動；
 * 欄位裡仍是上次帶入的值時跟著來源更新（來源推不出值就清空）。
 */
export function prefill(input, value) {
    if (!input.dataset.prefillBound) {
        input.dataset.prefillBound = '1';
        input.addEventListener('input', () => {
            input.dataset.userEdited = '1';
            clearPrefill(input);
        });
    }
    const isSystemValue = input.dataset.prefilled !== undefined && input.value === input.dataset.prefilled;
    if (!isSystemValue && (input.value.trim() !== '' || input.dataset.userEdited)) return;
    clearPrefill(input);
    if (!value) {
        if (isSystemValue) input.value = '';
        return;
    }
    input.value = value;
    input.dataset.prefilled = value;
    const note = document.createElement('div');
    note.className = 'form-text';
    note.textContent = PREFILL_NOTE;
    input.after(note);
    input.prefillNote = note;
}

/** 「清除目前的…」勾選只在存過密碼／金鑰時出現；藏起來時一併取消勾選 */
export function syncSecretClear(checkbox, stored) {
    checkbox.closest('.form-check').classList.toggle('d-none', !stored);
    if (!stored) checkbox.checked = false;
}

/** 欄位裡是沒改過的系統帶入值，而且所在頁籤沒顯示（使用者看不到它）——整份設定一起送出時不能寫入 */
export function isUnseenPrefill(input) {
    return input.dataset.prefilled === input.value && Boolean(input.closest('[data-panel].d-none'));
}

/**
 * 勾了 TLS 而 Port 仍是 25 時顯示提示；按了才改成 587（有些伺服器在 25 上用 STARTTLS，不代改）。
 * 回傳重新判斷的函式，以程式寫入欄位值之後呼叫。
 */
export function bindSmtpPortHint({ port, tls, hint, apply }) {
    const sync = () => hint.classList.toggle('d-none', !(tls.checked && port.value === '25'));
    tls.addEventListener('change', sync);
    port.addEventListener('input', sync);
    apply.addEventListener('click', () => {
        port.value = '587';
        sync();
    });
    sync();
    return sync;
}

const isIpLiteral = host => /^[\d.]+$/.test(host) || host.includes(':');

/** 目前網址（含子路徑）作為站台網址；localhost 與 IP 別人點不到，回空字串 */
export function siteUrlSuggestion(location = window.location) {
    const host = location.hostname;
    if (host === 'localhost' || host.endsWith('.localhost') || isIpLiteral(host)) return '';
    return location.origin + appUrl('/').replace(/\/$/, '');
}

/**
 * 由 AD 伺服器欄（一行一台，取第一台）的完整網域名推查詢基準 DN：
 * dc1.corp.example.com → DC=corp,DC=example,DC=com。
 * IP 與不到三段的名稱分不出哪一段是主機名，回空字串。
 */
export function adBaseDn(servers) {
    const first = String(servers ?? '').split('\n').map(s => s.trim()).find(Boolean) ?? '';
    const host = first.replace(/^ldaps?:\/\//i, '').replace(/\/.*$/, '').replace(/^([^:]*):\d+$/, '$1').replace(/\.$/, '');
    const labels = host.split('.');
    if (isIpLiteral(host) || labels.length < 3 || labels.some(l => !l)) return '';
    return labels.slice(1).map(l => `DC=${l}`).join(',');
}
