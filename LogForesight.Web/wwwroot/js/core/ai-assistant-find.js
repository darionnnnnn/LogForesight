/**
 * 「找資料」的回答：一句話變成一組條件。伺服器回的欄位名只寫在 readFind，其他地方用整理過的形狀。
 */
import { appUrl } from './paths.js';
import { button, linkButton } from './ui.js';
import { fact, metaLine, roleText, statusNote } from './elements.js';

/** 找得到資料的頁：頁面代號 → 名稱與網址 */
const TARGETS = {
    records: { name: '問題查詢', path: '/records' },
    audit: { name: '稽核紀錄', path: '/audit' }
};

const asList = value => (Array.isArray(value) ? value : value ? [value] : []);
const asQuery = value => (typeof value === 'string' ? value.replace(/^\?/, '') : null);

/** answer.find（後端 AiFindDto）→ { page, query, conditions, notes, options, optionsNote }；沒有這個欄位回 null */
export function readFind(answer) {
    const find = answer?.find;
    if (!find) return null;
    return {
        page: find.page ?? '',
        query: asQuery(find.query),
        conditions: asList(find.applied).map(c => ({ label: c.label, value: c.value, isDefault: c.isDefault === true })),
        notes: asList(find.notes),
        options: asList(find.choices).map(o => ({ label: o.label, query: asQuery(o.query) ?? '' })),
        optionsNote: find.choiceNote ?? ''
    };
}

/** 不必讓使用者先選、可以直接帶入的條件 */
export const isReady = find => find.query !== null && find.options.length === 0;

function conditionLine(title, conditions, choice) {
    const line = metaLine([title, choice, ...conditions.map(c => fact(c.label, c.isDefault ? `${c.value}（預設）` : c.value))]);
    line.classList.add('lf-ai__conditions');
    return line;
}

/**
 * 呈現一則找資料的結果。apply(query) 有給代表目標就是本頁、可以當場帶入；沒有就給一顆連到目標頁的按鈕。
 * applied 是帶入後的紀錄（{ before, choice, restored, failed }），restore 只有最新一則才給。
 */
export function renderFind(find, { applied, apply, restore } = {}) {
    const nodes = [];
    const target = TARGETS[find.page];

    if (applied && !applied.failed) {
        nodes.push(applied.restored
            ? roleText('lf-text-meta', '已還原成帶入前的條件。')
            : conditionLine('已帶入：', find.conditions, applied.choice));
        if (restore && !applied.restored) nodes.push(button('還原', { icon: 'arrow-counterclockwise', onClick: restore }));
    } else {
        if (applied?.failed) nodes.push(statusNote('error', '條件沒有帶入成功，請再試一次。'));
        const go = (text, query) => (apply
            ? button(text, { onClick: () => apply(query, find.options.length > 0 ? text : undefined) })
            : target && linkButton(text, appUrl(query ? `${target.path}?${query}` : target.path), { variant: 'outline-secondary' }));

        if (find.conditions.length > 0) nodes.push(conditionLine(find.options.length > 0 ? '其他條件：' : '會帶入：', find.conditions));
        if (find.options.length > 0) {
            const list = document.createElement('div');
            list.className = 'lf-ai__choices';
            list.append(...find.options.map(option => go(option.label, option.query)).filter(Boolean));
            nodes.push(roleText('lf-text-meta', find.optionsNote), list);
        } else if (find.query !== null) {
            nodes.push(go(apply ? '帶入條件' : `開啟${target?.name ?? ''}`, find.query));
        }
    }

    nodes.push(...find.notes.map(note => roleText('lf-text-meta', note)));
    return nodes.filter(Boolean);
}
