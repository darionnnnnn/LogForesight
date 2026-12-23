/**
 * 登入頁（docs/WEB-SPEC.md §9.0）。
 * 密碼欄是否顯示由後端的 Provider 決定（Stub 不需要密碼），前端不寫死。
 */

import { api } from '../core/api.js';
import { appUrl } from '../core/paths.js';
import { reveal } from '../core/motion.js';
import { withBusy } from '../core/ui.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { initBrandAlign } from '../core/brand-align.js';
import { isSafeReturnUrl } from '../core/safe-return-url.js';
import { statusNote } from '../core/elements.js';
import { takeSessionNotice } from '../core/session-notice.js';
import { clearAllConversations } from '../core/ai-assistant-store.js';

const form = document.getElementById('lf-login-form');
const accountInput = document.getElementById('account');
const passwordField = document.getElementById('password-field');
const passwordInput = document.getElementById('password');
const errorBox = document.getElementById('login-error');
const submitButton = document.getElementById('login-submit');
const providerHint = document.getElementById('provider-hint');

async function init() {
    try {
        // silent：登入頁還沒有 toast 容器，錯誤直接顯示在表單裡就好
        const options = await api.get('/api/auth/options', { silent: true });

        if (options.requiresPassword) {
            passwordField.classList.remove('d-none');
            passwordInput.setAttribute('required', 'required');
        } else {
            // 測試（Stub）模式：前端一切照舊——密碼欄照常顯示、照常輸入，前端驗證不變。
            // 免密碼發生在**後端**：密碼送到後端後，Stub 模式一律通過密碼驗證（不論輸入什麼，
            // 一般帳號由 StubAuthenticationProvider 放行、救援管理員 svc-lfadmin 由
            // ServerAdminAuthenticator 在 requiresPassword=false 下放行）。密碼欄設選填，留白也可。
            passwordField.classList.remove('d-none');
            providerHint.textContent = '測試模式：密碼不驗證，任意輸入或留空皆可登入';
        }
    } catch {
        showError('無法取得登入設定，請確認伺服器狀態。');
    }
}

form.addEventListener('submit', async event => {
    event.preventDefault();
    hideError();

    const account = accountInput.value.trim();
    if (!account) {
        setFieldError(accountInput, '請輸入帳號', { feedback: document.getElementById('account-error') });
        return;
    }
    clearFieldError(accountInput);

    const restore = withBusy(submitButton, '登入中');
    try {
        const result = await api.post('/api/auth/login', {
            account,
            password: passwordInput.value || null
        }, { silent: true });

        // returnUrl：被踢回登入頁前想去的位置。只接受站內相對路徑——
        // 直接採用外部網址會變成開放重新導向（釣魚可用它把使用者帶去偽站）
        // returnUrl 存的是 app 內路徑（不含掛載前綴），用 appUrl 還原成真正的網址
        const params = new URLSearchParams(location.search);
        const returnUrl = params.get('returnUrl');
        location.href = appUrl(isSafeReturnUrl(returnUrl) ? returnUrl : (result.landingPath || '/'));
    } catch (error) {
        showError(error.message);
        restore();
    }
});

function showError(message) {
    errorBox.textContent = message;
    reveal(errorBox, true);
}

function hideError() {
    reveal(errorBox, false);
}

/** 被踢回登入頁的原因（api.js 轉址前記下）：顯示一次，textContent 出口 */
function showSessionNotice() {
    const message = takeSessionNotice();
    if (message) form.before(statusNote('info', message));
}

// 登出、閒置逾時、換帳號都會經過登入頁：上一位使用者與 AI 的對話只在這裡清一次
clearAllConversations();
showSessionNotice();
init();

initBrandAlign();
window.LF_LOGIN_READY = true;
