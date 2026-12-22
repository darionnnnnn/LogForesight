/** 列內動作的「更多」下拉選單（問題查詢依問題視角、規則清單共用） */

import { button } from './ui.js';

/**
 * 表格容器會裁切溢出的內容，選單以 fixed 定位才能完整顯示在容器外；
 * 固定末欄每格各自一層，展開中的那一格由樣式表提到最上層（不被下一列的固定格蓋住）。
 * 選單項先把焦點交回「更多」再執行：視窗關閉時焦點回到開啟者，而選單項那時已經隱藏。
 *
 * actions：{ text, title, run, href?, opens? }。有 href 的是換頁連結；
 * 其餘是按鈕，預設宣告會開對話框，直接生效的動作帶 opens: false。
 */
export function moreMenu(actions) {
    const wrap = document.createElement('div');
    wrap.className = 'dropdown';
    const toggle = button('更多', { className: 'dropdown-toggle', title: '其他動作' });
    toggle.setAttribute('data-bs-toggle', 'dropdown');
    toggle.setAttribute('aria-expanded', 'false');
    toggle.setAttribute('data-bs-popper-config', '{"strategy":"fixed"}');
    // 不在「更多」上阻止冒泡：Bootstrap 收起其他已開選單的處理掛在 document 的冒泡階段，擋掉會讓兩列的選單同時開著；
    // 整列展開本來就略過按鈕上的點擊（ui.js 的列點擊排除 a／button）

    const menu = document.createElement('ul');
    menu.className = 'dropdown-menu dropdown-menu-end';
    // 選單的留白（ul／li）不是按鈕，點到會被整列展開的處理接走；在選單這一層擋下
    menu.addEventListener('click', event => event.stopPropagation());
    for (const action of actions) {
        // 換頁的動作用連結（不是按鈕、不宣告會開對話框）；其餘先收選單再執行
        const item = document.createElement(action.href ? 'a' : 'button');
        item.className = 'dropdown-item';
        item.textContent = action.text;
        item.title = action.title ?? '';
        if (action.href) {
            item.href = action.href;
        } else {
            item.type = 'button';
            if (action.opens !== false) item.setAttribute('aria-haspopup', 'dialog');
            item.addEventListener('click', () => {
                bootstrap.Dropdown.getOrCreateInstance(toggle).hide();
                toggle.focus();
                action.run();
            });
        }
        const li = document.createElement('li');
        li.appendChild(item);
        menu.appendChild(li);
    }
    wrap.append(toggle, menu);
    return wrap;
}
