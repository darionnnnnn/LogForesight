import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { gapFillLines, renderGapFill } from '../../LogForesight.Web/wwwroot/js/core/prtg-gap-fill.js';

const formatters = {
    formatNumber: v => String(v).replace(/\B(?=(\d{3})+(?!\d))/g, ','),
    formatDateTime: v => `<${v}>`
};

const base = {
    paused: false, code: 'working', text: '補抓中', pausedSince: null, lastScanAt: '2026-12-01T14:40:00',
    pendingGaps: 37, stoppedSensors: 4, intervalMinutes: 1, filledLast24h: 20, stillShortLast24h: 5,
    isHeavy: false, estimatedHours: null
};

function render(gap) {
    const dom = installDom();
    const host = dom.newElement('div');
    renderGapFill(host, gap, formatters);
    return host;
}

const cases = {
    workingShowsAllCounts() {
        const host = render(base);
        const text = host.textContent;
        assert.match(text, /運作中：補抓中/);
        assert.match(text, /待補 37 個缺口（最近掃描：<2026-12-01T14:40:00>）/);
        assert.match(text, /近 24 小時補回 20 個、確認無資料 5 個；停止回報 4 顆/);
        assert.doesNotMatch(text, /歷史回填/);
        assert.doesNotMatch(text, /尚未掃描/);
        // 狀態詞用圓點徽章：運作中是 success
        assert.equal(host.children[0].children[0].className, 'lf-badge lf-badge--success');
    },

    pausedShowsReasonAndSince() {
        const host = render({ ...base, paused: true, code: 'backoff', text: 'PRTG 請求失敗，稍後自動再試', pausedSince: '2026-12-01T11:00:00', intervalMinutes: 4 });
        const text = host.textContent;
        assert.match(text, /暫停：PRTG 請求失敗，稍後自動再試（自 <2026-12-01T11:00:00> 起）；目前每 4 分鐘再試一次/);
        assert.equal(host.children[0].children[0].className, 'lf-badge lf-badge--warning');
        const denied = render({ ...base, paused: true, code: 'access-denied', text: 'PRTG 拒絕存取', intervalMinutes: 8 });
        assert.match(denied.textContent, /每 8 分鐘再試一次/);
        // 設定面（未啟用、設定不齊、白名單為空）：不是暫停，徽章寫「未運作」、不用警示色、不寫重試
        for (const code of ['prtg-disabled', 'connection-not-configured', 'whitelist-empty']) {
            const off = render({ ...base, paused: true, code, text: '原因', pausedSince: '2026-12-01T11:00:00' });
            assert.equal(off.children[0].children[0].className, 'lf-badge lf-badge--neutral', code);
            assert.match(off.textContent, /^未運作：原因/, code);
            assert.doesNotMatch(off.textContent, /再試/, code);
            assert.doesNotMatch(off.textContent, /起）/, `${code}：起始時刻只是站台啟動時間，不顯示`);
        }
    },

    noGapsShowsZeroNotUnscanned() {
        const host = render({ ...base, code: 'no-gaps', text: '沒有缺口', pendingGaps: 0 });
        const text = host.textContent;
        assert.match(text, /待補 0 個缺口/);
        assert.doesNotMatch(text, /尚未掃描/);
        assert.doesNotMatch(text, /暫停/);
    },

    notScannedShowsUnscannedNotBlankOrZero() {
        const host = render({ ...base, code: 'starting', text: '剛啟動，尚未檢查', pendingGaps: null, lastScanAt: null });
        const text = host.textContent;
        // 剛啟動還沒檢查過：不是「運作中」（成功色），用中性的「準備中」
        assert.equal(host.children[0].children[0].className, 'lf-badge lf-badge--neutral');
        assert.match(text, /^準備中：剛啟動，尚未檢查/);
        assert.match(text, /待補：尚未掃描/);
        assert.doesNotMatch(text, /待補 0/);
        assert.doesNotMatch(text, /最近掃描/);
    },

    heavyHintOnlyWhenHeavy() {
        const light = gapFillLines({ ...base, pendingGaps: 1440, isHeavy: false }, formatters);
        assert.equal(light.heavy, null);
        assert.doesNotMatch(render({ ...base, pendingGaps: 1440 }).textContent, /建議改用歷史回填/);

        const heavy = render({ ...base, pendingGaps: 1441, isHeavy: true, estimatedHours: 25 });
        assert.match(heavy.textContent, /量大，建議改用歷史回填/);
        assert.match(heavy.textContent, /約需 25 小時/);
        assert.match(heavy.textContent, /待補 1,441 個缺口/);
    },

    externalTextIsPlainText() {
        const evil = '<b>粗體</b><img src=x onerror=alert(1)>';
        const host = render({ ...base, paused: true, code: 'backoff', text: evil });
        // 純文字：原樣出現在 textContent，沒有被解析成標籤節點
        assert.ok(host.textContent.includes(evil), host.textContent);
        const tags = [];
        const walk = n => { tags.push(n.tagName); n.children.forEach(walk); };
        walk(host);
        assert.ok(!tags.includes('B') && !tags.includes('IMG'), tags.join(','));
    },

    emptyGapClearsHost() {
        const dom = installDom();
        const host = dom.newElement('div');
        renderGapFill(host, base, formatters);
        assert.ok(host.children.length > 0);
        renderGapFill(host, undefined, formatters);
        assert.equal(host.children.length, 0);
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
try { await cases[name](); console.log(`PASS ${name}`); }
catch (error) { console.error(`FAIL ${name}: ${error.stack || error.message}`); process.exitCode = 1; }
