/**
 * 「找資料」的回答：一句話變成一組條件（後端 AiFindDto）。這裡只負責呈現，帶入與還原由對話外殼處理。
 */
import { appUrl } from './paths.js';
import { button, linkButton } from './ui.js';
import { fact, metaLine, roleText } from './elements.js';

/** 找得到資料的頁：頁面代號 → 名稱與網址 */
const TARGETS = {
    records: { name: '問題查詢', path: '/records' },
    audit: { name: '稽核紀錄', path: '/audit' }
};

const DOUBLE_CLICK_MS = 500;

/** 不必讓使用者先選、可以直接帶入的條件 */
export const isReady = find => find.query !== null && find.choices.length === 0;

const conditionLine = (title, conditions, choice) =>
    metaLine([title, choice, ...conditions.map(c => fact(c.label, c.isDefault ? `${c.value}（預設）` : c.value))]);

/** 帶入後「還原」就出現在剛按下的位置：連點兩下的第二下不算 */
function restoreButton(restore) {
    const shownAt = Date.now();
    return button('還原', { icon: 'arrow-counterclockwise', onClick: () => { if (Date.now() - shownAt >= DOUBLE_CLICK_MS) restore(); } });
}

/**
 * 呈現一則找資料的結果。apply(query, choice) 有給代表目標就是本頁、可以當場帶入；沒有就給連到目標頁的按鈕，按下時呼叫 onNavigate。
 * applied 是帶入後的紀錄（{ choice, restored }）；restore 只有最近一次帶入的才給。
 */
export function renderFind(find, { applied, apply, restore, onNavigate }) {
    const target = TARGETS[find.page];
    const go = (text, query, choice) => {
        if (apply) return button(text, { onClick: () => apply(query, choice) });
        const link = linkButton(text, appUrl(`${target.path}?${query}`), { variant: 'outline-secondary' });
        link.addEventListener('click', onNavigate);
        return link;
    };

    const nodes = [];
    if (applied?.restored) {
        nodes.push(roleText('lf-text-meta', '已還原成帶入前的條件。'));
    } else if (applied) {
        nodes.push(conditionLine('已帶入：', find.applied, applied.choice && fact(find.choiceLabel, applied.choice)));
        if (restore) nodes.push(restoreButton(restore));
    } else {
        const mustChoose = find.choices.length > 0;
        if (find.applied.length > 0) nodes.push(conditionLine(mustChoose ? '其他條件：' : '會帶入：', find.applied));
        if (mustChoose) {
            const list = document.createElement('div');
            list.className = 'lf-ai__choices';
            if (apply || target) list.append(...find.choices.map(({ label, query }) => go(label, query, label)));
            nodes.push(roleText('lf-text-meta', find.choiceNote), list);
        } else if (find.query !== null && (apply || target)) {
            nodes.push(go(apply ? '帶入條件' : `開啟${target.name}`, find.query));
        }
    }
    nodes.push(...find.notes.map(note => roleText('lf-text-meta', note)));
    return nodes;
}
