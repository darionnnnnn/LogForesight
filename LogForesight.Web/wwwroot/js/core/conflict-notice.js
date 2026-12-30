/** 版本衝突（409）的常駐訊息：使用者、規則、主機三個編輯視窗共用。 */
import { statusNote } from './elements.js';
import { button } from './ui.js';

export function conflictNotice(onReload) {
    const warning = document.createElement('div');
    warning.className = 'lf-text-meta mb-2';
    warning.textContent = '重新載入會換成最新內容，剛才填的不會保留。';
    return [
        statusNote('warning', '這筆資料剛被其他人修改，請重新載入後再改。'),
        warning,
        button('重新載入', { variant: 'outline-secondary', onClick: onReload })
    ];
}
