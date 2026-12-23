/**
 * 一題的送出、查進度與取消。同一時間只有一題，沒有題目時不送任何請求。
 *
 * 伺服器 45 秒沒被查到進度就當作使用者離開並取消，所以背景分頁也照常查，不暫停。
 */
import { api } from './api.js';
import { createSeqGuard, pollWhile } from './async-guards.js';

const CHECK_MS = 1500;
const CHECK_TIMEOUT_MS = 10000;
const CHECK_BACKOFF_MAX_MS = 10000;
const MAX_CHECK_FAILURES = 8;   // 連不上超過伺服器保留的時間，再查也只會得到「找不到」

const BUSY_TEXT = 'AI 目前忙碌或無法回應，稍後再試。';
const LOST_TEXT = '這題沒有等到回覆，請重送。';

/** 題號由前端產生：回應還沒回來就換頁，下一頁照樣查得到這一題 */
export function newQuestionId() {
    // randomUUID 只有 https 才有，內網站台多半是 http
    return [...crypto.getRandomValues(new Uint8Array(16))].map(byte => byte.toString(16).padStart(2, '0')).join('');
}

/**
 * onProgress(dto)：排隊或回答中；onAnswer(answer)、onFailure(message)：結束，各題恰好一次。
 * 取消或改問下一題之後，先前那一題的回應一律丟棄。
 */
export function createQuestionRunner({ onProgress, onAnswer, onFailure }) {
    const guard = createSeqGuard();
    let polling = null;
    let currentId = null;

    const discard = id => api.delete(`/api/ai/questions/${encodeURIComponent(id)}`, { silent: true }).catch(() => { /* 沒人查進度，伺服器 45 秒後自行取消 */ });

    function stop() {
        polling?.stop();
        polling = null;
        currentId = null;
        return guard.next();
    }

    function finish(report) {
        stop();
        report();
        return false;
    }

    /** 依進度推進；回傳 false 代表這題已結束 */
    function advance(question) {
        if (question?.state === 'done') return finish(() => onAnswer(question.answer ?? {}));
        if (question?.state === 'failed') return finish(() => onFailure(question.message || BUSY_TEXT));
        onProgress(question);
        return true;
    }

    async function check(seq, id) {
        let question;
        try {
            question = await api.get(`/api/ai/questions/${encodeURIComponent(id)}`, { silent: true, background: true, timeoutMs: CHECK_TIMEOUT_MS });
        } catch (error) {
            if (!guard.isCurrent(seq)) return false;
            if (error?.status === 404 || polling.failures + 1 >= MAX_CHECK_FAILURES) return finish(() => onFailure(LOST_TEXT));
            throw error;   // 交給 pollWhile 拉長間隔再查
        }
        return guard.isCurrent(seq) ? advance(question) : false;
    }

    function watch(seq, id) {
        currentId = id;
        polling = pollWhile(() => check(seq, id), CHECK_MS, { backoffMaxMs: CHECK_BACKOFF_MAX_MS });
    }

    return {
        /** body.id 用 {@link newQuestionId} 產生 */
        async ask(body) {
            const seq = stop();
            currentId = body.id;
            // 換頁後按「上一頁」回來，已由 resume 接著等同一題：這時送出的結果才到，不能把它取消
            const resumed = () => !guard.isCurrent(seq) && currentId === body.id;
            let question;
            try {
                question = await api.post('/api/ai/questions', body, { silent: true });
            } catch (error) {
                // 沒有拿到伺服器的答覆，但它可能已經收下這題：不取消的話，重送會被「還有一題在處理中」擋下
                if (!error?.status && !resumed()) discard(body.id);
                if (guard.isCurrent(seq)) finish(() => onFailure(error?.message || BUSY_TEXT));
                return;
            }
            if (!guard.isCurrent(seq)) {
                if (!resumed()) discard(body.id);   // 取消比送出先到伺服器時，這裡再取消一次，不占名額
                return;
            }
            if (advance(question)) watch(seq, body.id);
        },
        /** 換頁後接著等同一題；沒有在等的就停止查進度 */
        resume(id) {
            const seq = stop();
            if (id) watch(seq, id);
        },
        cancel() {
            const id = currentId;
            stop();
            if (id) discard(id);
        }
    };
}
