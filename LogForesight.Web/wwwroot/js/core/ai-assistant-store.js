/**
 * 詢問 AI 的對話保留：換頁後還在，關掉分頁就沒有（sessionStorage）。
 *
 * - 鍵含使用者 Id，換帳號看不到前一人的內容；登入頁載入時整批清空（clearAllConversations）。
 * - 鍵也含站台版本：分頁開著跨過升級時，上一版存的訊息這一版不一定畫得出來，從頭開始。
 * - 「問這頁」的一串綁「頁面代號＋查詢字串」：條件不同，數字就不同，不能接在同一串裡。
 * - 最多 5 串，超過丟最久沒問的；「問操作」跨頁共用一串，不丟。
 * - 記憶體裡的這一份才是正本，瀏覽器不給存時照樣能對話，只是換頁後不在。
 */
import { safeSession } from './storage.js';

const PREFIX = 'lf.ai.chat.';
const MAX_THREADS = 5;

export const MANUAL_KEY = 'manual';
export const FIND_KEY = 'find';

export function pageThreadKey(page, query) {
    // 翻頁與每頁筆數不是條件：翻到第 2 頁還是同一串對話
    const params = new URLSearchParams(query);
    params.delete('page');
    params.delete('pageSize');
    params.sort();   // 同一組條件，參數順序不同也是同一串
    return `page:${page}?${params}`;
}

/** 找到的是不是同一批資料：排序只影響呈現；多選的值由各頁依畫面上的順序寫回網址，不看先後 */
export function sameConditions(a, b) {
    const normalized = query => {
        const params = new URLSearchParams(query);
        for (const name of ['page', 'pageSize', 'sort', 'dir']) params.delete(name);
        return [...params].map(([name, value]) => `${name}=${value.split(',').sort()}`).sort().join('&');
    };
    return normalized(a) === normalized(b);
}

/** 登入頁用：此時還不知道是誰，依前綴清掉所有人的對話 */
export function clearAllConversations() {
    safeSession.removeByPrefix(PREFIX);
}

function read(storageKey) {
    try {
        const saved = JSON.parse(safeSession.get(storageKey) ?? 'null');
        if (Array.isArray(saved?.threads)) return saved;
    } catch { /* 內容壞了就當作沒有 */ }
    return { threads: [], pending: null, open: false, wide: false, tab: null };
}

/**
 * state：{ threads: [{ key, mode, page, query, title, focus, unread, messages }], pending, open, wide, tab }
 * pending 是進行中的那一題（{ id, key, at }），換頁後接著等。改完內容呼叫 save()。
 */
export function createConversationStore(userId, siteVersion) {
    const storageKey = `${PREFIX}${userId}.${siteVersion}`;
    const state = read(storageKey);
    const get = key => state.threads.find(thread => thread.key === key) ?? null;
    const save = () => safeSession.set(storageKey, JSON.stringify(state));

    // 別的分頁換人登入時沒經過這個分頁的登入頁，前一人的對話還留著：只留下目前這一份
    clearAllConversations();
    save();

    return {
        state,
        get,
        save,
        /** 按「上一頁」回來時，記憶體裡的是離開當時的內容：換成後來存下的 */
        reload() {
            Object.assign(state, read(storageKey));
        },
        /** 取得或建立一串並排到最新；超過上限時丟最久沒問的 */
        ensure(key, initial) {
            const thread = get(key) ?? { key, messages: [], focus: [], unread: false, ...initial };
            state.threads = [...state.threads.filter(other => other !== thread), thread];
            while (state.threads.length > MAX_THREADS) {
                const oldest = state.threads.find(other => other.key !== MANUAL_KEY);
                state.threads = state.threads.filter(other => other !== oldest);
            }
            return thread;
        },
        remove(key) {
            state.threads = state.threads.filter(thread => thread.key !== key);
        }
    };
}
