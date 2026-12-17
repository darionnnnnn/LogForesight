/**
 * 校準數值匯出（prtg-calibration.js）：殘留判定卡的容量揭露列、判定查詢失敗時的錯誤區塊位置與清除。
 * 去掉 import／export 後整個模組以替身執行；guardLoad 替身照共用版的形狀：說明與重試放進第一個容器、其餘清空。
 * LF_JS_ROOT 可指向另一份 wwwroot/js（以修改前的版本確認案例會紅）。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = process.env.LF_JS_ROOT ?? path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const { byId, newElement } = installDom();

const CARD_KEYS = ['prtg-value-baseline', 'prtg-rule-thresholds', 'triggered-fetch-magnitude', 'residual-credential-thresholds'];

function load(apiGet) {
    byId.clear();
    for (const id of ['calibration-calc-btn', 'calibration-status-hint', 'calibration-empty', 'calibration-cards',
        'calibration-export-btn', 'calibration-override-check', 'calibration-export-size-hint']) {
        byId.set(id, newElement('div'));
    }
    byId.get('calibration-cards').classList.add('d-none');
    for (const key of CARD_KEYS)
        for (const prefix of ['metrics', 'badge', 'thresholds', 'explanations']) byId.set(`${prefix}-${key}`, newElement('div'));

    const spy = { retries: [] };
    const stubs = {
        api: { get: apiGet },
        saveBlobAsFile: () => { },
        toast: () => { },
        withBusy: () => () => { },
        renderLoading: el => { el.replaceChildren(); el.textContent = '載入中'; },
        renderSpinner: (el, text) => { el.replaceChildren(); el.textContent = text; },
        renderEmpty: (el, { title, hint }) => { el.replaceChildren(); el.textContent = `${title}｜${hint ?? ''}`; },
        statusNote: (_kind, text) => { const node = newElement('span'); node.textContent = text; return node; },
        formatNumber: value => String(value),
        formatTime: () => '10:00',
        guardLoad: async (containers, fn) => {
            try { return await fn(); }
            catch {
                const targets = [containers].flat().filter(Boolean);
                targets.forEach((container, index) => {
                    if (index === 0) {
                        container.replaceChildren();
                        const block = newElement('div');
                        block.textContent = '載入失敗';
                        const retry = newElement('button');
                        retry.textContent = '重試';
                        container.appendChild(block);
                        container.appendChild(retry);
                        spy.retries.push(() => stubs.guardLoad(containers, fn));
                    } else container.replaceChildren();
                });
                return undefined;
            }
        }
    };
    const src = fs.readFileSync(path.join(jsRoot, 'pages', 'prtg-calibration.js'), 'utf8').replaceAll('\r\n', '\n')
        .replace(/^import[^;]+;$/gm, '')
        .replace(/^export function/gm, 'function');
    const names = Object.keys(stubs);
    const module = new Function(...names, `${src}\nreturn { renderAssessment, runAssessment };`)(...names.map(n => stubs[n]));
    return { ...module, spy };
}

const residual = metrics => ({
    canExport: false,
    prtgValueBaseline: { keyMetrics: {} }, prtgRuleThresholds: { keyMetrics: {} }, triggeredFetchMagnitude: { keyMetrics: {} },
    residualCredentialThresholds: {
        itemName: '殘留判定門檻', status: 'Available', isEligible: true,
        keyMetrics: { CandidateHostDays: 120, DistinctCoverageDays: 30, SampledCandidates: 118, TruncatedRatio: 0, MatchedCount: 3, ...metrics }
    }
});

const metricText = () => byId.get('metrics-residual-credential-thresholds').textContent;

const cases = {
    /** C2-1：揭露值為零或空時不顯示（既有的 0 值指標照常顯示） */
    disclosureHiddenWhenZero() {
        const { renderAssessment } = load(async () => ({}));
        renderAssessment(residual({
            HistoryCoverageFrom: null, CandidatesExcludedByCapacity: 0, CandidatesBeyondCountLimit: 0, RecordsSkippedOversize: 0
        }));
        const text = metricText();
        assert.ok(text.includes('明細截斷比例'), text);
        for (const label of ['歷史只納入', '因資料量未判定的候選', '超過筆數上限未取的候選', '內容過大而略過的紀錄'])
            assert.ok(!text.includes(label), `${label} 不應出現：${text}`);
    },

    /** C2-1：揭露值非零時以白話標籤顯示 */
    disclosureShownWhenNonZero() {
        const { renderAssessment } = load(async () => ({}));
        renderAssessment(residual({
            HistoryCoverageFrom: '2026-10-01', CandidatesExcludedByCapacity: 12, CandidatesBeyondCountLimit: 30, RecordsSkippedOversize: 1
        }));
        const text = metricText();
        assert.ok(text.includes('歷史只納入2026-10-01 起'), text);
        assert.ok(text.includes('因資料量未判定的候選（筆）12'), text);
        assert.ok(text.includes('超過筆數上限未取的候選（筆）30'), text);
        assert.ok(text.includes('內容過大而略過的紀錄（筆）1'), text);
    },

    /** D-2：校準狀態對到設計系統標記的變體；未知值與無法取得為中性，文字照後端 */
    statusBadgeVariants() {
        const { renderAssessment } = load(async () => ({}));
        const cases = [['Sufficient', 'success'], ['Available', 'info'], ['Insufficient', 'warning'], ['Unavailable', 'neutral'], ['Whatever', 'neutral']];
        for (const [status, variant] of cases) {
            const data = residual({});
            data.residualCredentialThresholds.status = status;
            data.residualCredentialThresholds.statusText = `文字-${status}`;
            renderAssessment(data);
            const badge = byId.get('badge-residual-credential-thresholds');
            assert.equal(badge.className, `lf-badge lf-badge--${variant}`, status);
            assert.equal(badge.textContent, `文字-${status}`);
        }
    },

    /** C2-2／C2-3：失敗說明與重試在工具列下方的區塊（不在按鈕旁的狀態列），卡片收起；重試或重新計算成功後清除 */
    async errorBlockBelowToolbarAndClearedOnSuccess() {
        let fail = true;
        const { runAssessment, spy } = load(async () => {
            if (fail) throw new Error('capacity');
            return residual({});
        });

        await runAssessment();

        const errorEl = byId.get('calibration-empty');
        const hint = byId.get('calibration-status-hint');
        assert.ok(errorEl.textContent.includes('載入失敗') && errorEl.textContent.includes('重試'), errorEl.textContent);
        assert.ok(!hint.textContent.includes('載入失敗'), `狀態列不得放錯誤區塊：${hint.textContent}`);
        assert.ok(byId.get('calibration-cards').classList.contains('d-none'), '失敗時卡片收起');

        // 重試成功：錯誤區塊清掉、卡片出現、狀態列是完成訊息
        fail = false;
        await spy.retries[0]();
        assert.equal(errorEl.textContent, '');
        assert.ok(!byId.get('calibration-cards').classList.contains('d-none'));
        assert.ok(hint.textContent.includes('計算完成'), hint.textContent);

        // 再失敗一次後用「重新計算」成功，同樣清掉
        fail = true;
        await runAssessment();
        assert.ok(errorEl.textContent.includes('載入失敗'));
        fail = false;
        await runAssessment();
        assert.equal(errorEl.textContent, '');
        assert.ok(!byId.get('calibration-cards').classList.contains('d-none'));
    }
};

const name = process.argv[2];
if (!name) {
    Object.keys(cases).forEach(key => console.log(key));
    process.exit(0);
}
if (!cases[name]) {
    console.error(`未知案例：${name}`);
    process.exit(2);
}
await cases[name]();
console.log(`PASS ${name}`);
