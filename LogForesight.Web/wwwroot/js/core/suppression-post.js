/**
 * 建立抑制的唯一送出處與舊筆比對。同一目標與範圍已經有一筆未到期的，沒帶對它的建立時間就回 409、
 * 什麼都不改；各入口對舊筆的處理不同（寫在視窗裡、用確認框問、只說明），送出與比對只有這一份。
 */

import { api } from './api.js';
import { confirmAction } from './ui.js';

/** 回 null＝已建立；回字串＝被舊筆擋下（伺服器的訊息）。silent：409 由呼叫端呈現，不先跳通用的錯誤通知 */
async function post(path, body) {
    try {
        await api.post(path, body, { silent: true });
        return null;
    } catch (error) {
        if (error.status === 409) return error.message;
        throw error;
    }
}

/** 抑制清單裡和這次請求同一個目標與範圍、還沒到期的那一筆（沒有為 null） */
export function findActive(list, request) {
    const same = (a, b) => String(a ?? '').toLowerCase() === String(b ?? '').toLowerCase();
    const type = request.targetType ?? 'Rule';
    const scope = request.scope ?? 'Host';
    const key = { Rule: 'ruleId', Signature: 'signatureKey', Correlation: 'correlationPatternId', Volume: 'volumeKind' }[type];
    return (list ?? []).find(s => (s.targetType ?? 'Rule') === type && !s.isExpired && s.scope === scope &&
        same(s[key], request[key]) &&
        (scope !== 'Host' || same(s.host, request.host)) &&
        (scope !== 'Group' || same(s.hostGroupId, request.hostGroupId))) ?? null;
}

/**
 * 送出建立抑制。回 null＝已建立；回 { old, list }＝被 old 擋下、什麼都沒改（list 是重讀的抑制清單）。
 * 409 只帶一句訊息，所以重讀清單找出那一筆；找不到代表它剛被解除，當新增再送。
 * 其他失敗照擲（含讀不到清單時的衝突訊息），由呼叫端提示。
 */
export async function submitSuppression(path, body) {
    // 規則抑制的目標在路徑上、不在本文裡
    const fromPath = /\/api\/rules\/([^/]+)\/suppressions$/.exec(path);
    const target = fromPath ? { ...body, ruleId: decodeURIComponent(fromPath[1]) } : body;
    const { replacesCreatedAt, ...fresh } = body;
    let conflict = await post(path, body);
    for (let attempt = 0; conflict !== null; attempt++) {
        let list;
        try {
            list = await api.get('/api/rules/suppressions', { silent: true });
        } catch {
            throw new Error(conflict);
        }
        const old = findActive(list, target);
        if (old !== null) return { old, list };
        if (attempt > 0) throw new Error(conflict);
        conflict = await post(path, fresh);
    }
    return null;
}

/** 舊筆的說明句：原因、期限、建立人由後端組好 */
export const existingSuppressionText = old => `這個範圍已經有一筆抑制：${old.summary}。`;

/**
 * 有舊筆時用確認框問要不要取代；取代帶看到那一筆的建立時間，期間又被換掉就再問一次。
 * 只給本身不是視窗的入口用（視窗不疊開第二層）。
 * outcome：created／replaced／kept（保留原本的）／aborted（Esc、點遮罩、右上角關閉＝整個不做）。
 */
export async function createSuppressionAsking(path, body) {
    let blocked = await submitSuppression(path, body);
    let asked = false;
    while (blocked !== null) {
        const existing = existingSuppressionText(blocked.old);
        const replace = await confirmAction({
            title: '這個範圍已經有一筆抑制',
            message: `${existing}\n要用這次的設定取代它嗎？`,
            confirmText: '取代',
            cancelText: '保留原本的'
        });
        if (replace === null) return { outcome: 'aborted', existing };
        if (!replace) return { outcome: 'kept', existing };
        asked = true;
        blocked = await submitSuppression(path, { ...body, replacesCreatedAt: blocked.old.createdAt });
    }
    return { outcome: asked ? 'replaced' : 'created' };
}
