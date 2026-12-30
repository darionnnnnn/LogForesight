/** 指派 PRTG 裝置前要讓人知道的事：目前對到哪台、誰會停止自動對應。三個指派入口共用。 */

import { confirmAction } from '../core/ui.js';

const isMapped = current => current?.source === 'manual' || current?.source === 'auto';
const hostText = current => current.hostName || `Host ID: ${current.hostId}`;
/** 兩種回應的欄位名不同：搜尋結果是 objid／name，衝突清單是 deviceObjid／deviceName */
const idOf = device => device.objid ?? device.deviceObjid;
const nameOf = device => device.name ?? device.deviceName ?? String(idOf(device));

export function currentAssignmentText(current) {
    if (isMapped(current)) return `目前對到 ${hostText(current)}（${current.source === 'manual' ? '人工指定' : '自動對應'}）`;
    if (current?.source !== 'conflict') return '';
    return current.sharedHostCount > 1
        ? `目前沒有歸到任何主機（這個 IP 有 ${current.sharedHostCount} 台主機共用）`
        : '目前沒有歸到任何主機';
}

/** 衝突清單的列沒有原對應時不帶 current：一 IP 多主機那一型的台數就是候選主機數 */
const currentOf = device => device.current ?? (device.conflictKind === 'multi-host'
    ? { source: 'conflict', sharedHostCount: device.candidateHosts?.length ?? 0 }
    : null);

/** 有原本對得到主機的裝置會換主機或失去對應時回確認內容，否則回 null */
export function reassignmentWarning(devices, targetHostId, batch = false, targetName = null) {
    const selected = new Set(devices.map(idOf));
    const moving = devices.filter(d => isMapped(d.current) && d.current.hostId !== targetHostId);
    // 人工指定其中一台後，同 IP 沒選到的裝置不再自動對應（指到原本那台也一樣）
    const losing = new Map();
    for (const device of devices) {
        for (const other of device.sameIp ?? []) {
            if (other.current?.source === 'auto' && !selected.has(other.objid)) losing.set(other.objid, other);
        }
    }
    // 靠名稱對到目標主機的裝置：目標主機一有指定的裝置，它們就停止對應
    const byName = new Map();
    for (const device of devices) {
        for (const other of device.nameMatched ?? []) {
            if (other.current?.hostId === targetHostId && !selected.has(other.objid) && !losing.has(other.objid)) {
                byName.set(other.objid, other);
            }
        }
    }
    if (moving.length === 0 && losing.size === 0 && byName.size === 0) return null;
    const stopping = map => [...map.values()].map(o => `${o.name ?? o.objid}（目前對到 ${hostText(o.current)}）`).join('、');

    const lines = [];
    if (!batch) {
        const to = targetName || `Host ID: ${targetHostId}`;
        // 確認框蓋住後面視窗的目標主機，第一句要同時寫出原本的與要改給的那一台
        const verb = moving.length > 0 ? '要改派給' : '要指派給';
        lines.push(`「${nameOf(devices[0])}」${currentAssignmentText(currentOf(devices[0])) || '目前沒有歸到任何主機'}，${verb} ${to}。`);
    } else if (moving.length > 0) {
        const from = moving.map(d => `${nameOf(d)}（目前對到 ${hostText(d.current)}）`);
        lines.push(`其中 ${moving.length} 台目前對到別的主機：${from.join('、')}。`);
    }
    if (losing.size > 0) {
        lines.push(`同一個 IP 的這些裝置會改成不自動對應，資料會停收：${stopping(losing)}。`);
    }
    if (byName.size > 0) {
        lines.push(`這些裝置是靠名稱對到這台主機的，指派後會停止對應，資料會停收：${stopping(byName)}。`);
    }
    if (moving.length > 0) {
        lines.push('過去的紀錄留在原主機，不會搬。');
        lines.push('數值類的規則要在新主機重新累積天數。');
    }
    return lines.join('\n');
}

/** true＝可以送出（不需要確認，或使用者按了確認；Esc、點遮罩、右上角關閉都是不做） */
export async function confirmReassignment(devices, targetHostId, targetName = null) {
    const message = reassignmentWarning(devices, targetHostId, false, targetName);
    if (message === null) return true;
    return await confirmAction({ title: '確認改派裝置', message, confirmText: '確認指派', confirmVariant: 'primary' }) === true;
}
