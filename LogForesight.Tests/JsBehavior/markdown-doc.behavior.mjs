import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// markdown-lite 只用到 createElement／createTextNode／appendChild／classList.toggle／replaceChildren，
// 替身只補這幾個——缺什麼就直接爆錯，比默默通過好
class Node {
    constructor(tag) { this.tagName = tag.toUpperCase(); this.children = []; this.className = ''; this._text = ''; }
    get textContent() { return this._text || this.children.map(c => c.textContent).join(''); }
    set textContent(v) { this._text = String(v); this.children = []; }
    appendChild(c) { this.children.push(c); return c; }
    replaceChildren(...n) { this.children = [...n]; this._text = ''; }
    get classList() {
        const self = this;
        return {
            toggle(name, on) {
                const set = new Set(self.className.split(' ').filter(Boolean));
                if (on) set.add(name); else set.delete(name);
                self.className = [...set].join(' ');
            },
            contains: name => self.className.split(' ').includes(name)
        };
    }
}
globalThis.document = {
    createElement: tag => new Node(tag),
    createTextNode: text => ({ tagName: '#text', textContent: String(text) })
};

const { renderAiText, aiPlainText } = await import('../../LogForesight.Web/wwwroot/js/core/markdown-lite.js');

const sample = ['## 常用操作', '1. 第一步', '2. 第二步', '', '**注意：**刪除後無法復原。', '', '一般段落。', '- 甲', '- 乙'].join('\n');
const blocks = container => container.children.map(c => `${c.tagName}.${c.className}`);

const cases = {
    documentMode() {
        const container = new Node('div');
        renderAiText(container, sample, { asDocument: true });
        assert(container.classList.contains('lf-doc'));
        // 段落標題是語意 h3、清單不帶 Bootstrap 間距 class、「注意：」段落是提示框
        assert.deepEqual(blocks(container), ['H3.lf-doc__heading', 'OL.', 'P.lf-doc__note', 'P.', 'UL.']);
        assert.equal(container.children[2].children[0].tagName, 'STRONG');
    },
    defaultModeUnchanged() {
        // AI 回覆等其他呼叫端不受影響：維持原本的緊湊呈現，不加 lf-doc
        const container = new Node('div');
        container.className = 'lf-doc';
        renderAiText(container, sample);
        assert(!container.classList.contains('lf-doc'));
        assert.deepEqual(blocks(container), ['DIV.fw-semibold mb-1', 'OL.mb-2 ps-3', 'DIV.mb-1', 'DIV.mb-1', 'UL.mb-2 ps-3']);
    },
    titleLineStripped() {
        const scriptDir = path.dirname(fileURLToPath(import.meta.url));
        const source = fs.readFileSync(path.resolve(scriptDir, '../../LogForesight.Web/wwwroot/js/pages/help-manual.js'), 'utf8').replaceAll('\r\n', '\n');
        const start = source.indexOf('function withoutTitleLine(content)');
        assert(start >= 0, '找不到 withoutTitleLine');
        const end = source.indexOf('\n}\n', start) + 2;
        const withoutTitleLine = new Function(`${source.slice(start, end)}\nreturn withoutTitleLine;`)();
        // 只拿掉開頭的「# 章名」，段落標題（##）與後續內容不動
        assert.equal(withoutTitleLine('# 名詞解釋\r\n\r\n## 基本單位\r\n內文'), '\r\n## 基本單位\r\n內文');
        assert.equal(withoutTitleLine('## 直接是段落\n內文'), '## 直接是段落\n內文');
        assert.equal(withoutTitleLine(null), '');
    },
    latexArrowConverted() {
        // AI 回覆中的 $\rightarrow$ 換成「→」，粗體裡的也換（docs/archive/FEEDBACK-69-PLAN.md X1）
        const text = flatText(render('嘗試登入 $\\rightarrow$ 修改權限 $\\Rightarrow$ 抹除痕跡，**$\\leq$ 3 次**'));
        assert.equal(text, '嘗試登入 → 修改權限 ⇒ 抹除痕跡，≤ 3 次');
    },
    latexLookalikesUntouched() {
        // 反例：金額、成對 $ 之間是一般文字、認不得的指令、行內代碼——一律原樣
        assert.equal(flatText(render('授權費 $100')), '授權費 $100');
        assert.equal(flatText(render('花了 $5 和 $10')), '花了 $5 和 $10');
        assert.equal(flatText(render('未知 $\\foo$ 指令')), '未知 $\\foo$ 指令');
        assert.equal(flatText(render('用 `$\\rightarrow$` 表示')), '用 $\\rightarrow$ 表示');
    },
    latexPairsConverted() {
        const R = String.raw;
        for (const [input, want] of [
            [R`嘗試登入 $\rightarrow$ 修改權限 $\Rightarrow$ 抹除痕跡`, '嘗試登入 → 修改權限 ⇒ 抹除痕跡'],
            [R`$\leq$ 3 次`, '≤ 3 次'],
            [R`結果 $$\to$$ 下一步`, '結果 → 下一步'],
            [R`結果 $$\to$ 下一步`, '結果 $→ 下一步'],
            [R`內側有空白 $ \rightarrow $ 也轉`, '內側有空白 → 也轉'],
            [R`$01:02\text{:}09$`, '01:02:09'],
            [R`於$01:02\text{:}09$被鎖定`, '於01:02:09被鎖定'],
            [R`$\mathrm{CPU} \geq 90\%$`, 'CPU ≥ 90%'],
            [R`$\text{CPU}\ 90\%$`, 'CPU 90%'],
            [R`$\text{登入失敗} \rightarrow \text{帳號鎖定}$`, '登入失敗 → 帳號鎖定'],
            [R`$$\text{A} \to \text{B}$$`, 'A → B'],
            [R`$90\%$ 以上`, '90% 以上'],
            [R`WEB01$ 於 $01:02\text{:}09$ 被鎖定`, 'WEB01$ 於 01:02:09 被鎖定'],
            [R`花了 $100，狀態 $\rightarrow$ 恢復`, '花了 $100，狀態 → 恢復'],
            [R`花了$100，狀態$\text{A}\to\text{B}$恢復`, '花了$100，狀態A→B恢復'],
            [R`$\text{90\%}$`, '90%']
        ]) assert.equal(flatText(render(input)), want, input);
    },
    // 只放得下字串的地方（清單欄、滑過提示、CSV）：同一套規則，粗體與行內代碼只留文字
    plainTextSharesTheSameRules() {
        const R = String.raw;
        for (const [input, want] of [
            [R`**svchost** 於 $01:02\text{:}09$ 停止`, 'svchost 於 01:02:09 停止'],
            [R`帳號 SRV01$ 登入 $\rightarrow$ 鎖定`, '帳號 SRV01$ 登入 → 鎖定'],
            ['執行 `net use $\\to$` 失敗', R`執行 net use $\to$ 失敗`],
            ['第一行\n第二行', '第一行 第二行'],
            [null, ''],
            [undefined, '']
        ]) assert.equal(aiPlainText(input), want);
    },
    latexPairsUntouched() {
        // 電腦帳號、管理共用、環境變數、金額、認不得的指令：一個字都不動
        const R = String.raw;
        for (const input of [
            R`授權費 $100`,
            R`花了 $5 和 $10`,
            R`未知 $\foo$ 指令`,
            R`帳號 SRV01$ 以 CORP\ne 登入 SRV02$ 之後停止`,
            R`$env:TEMP\to 與 $LASTEXITCODE`,
            R`把 $TEMP\ne 的內容給 SRV01$`,
            '由 \\\\FS01\\C$\\to\\ 複製到 \\\\FS01\\ADMIN$',
            R`$\text{CORP\admin}$`,
            R`$\text{CPU}_{max}$`,
            R`$\frac{1}{2}$`,
            R`$C:\Windows\to$`,
            // 只有邊界擋得住的兩例：開頭 $ 屬於前面的字（管理共用）、結尾 $ 屬於後面的字（變數）
            R`\\FS01\C$\to, D$`,
            R`$dir\to$name`,
            R`$x_1 + y$`
        ]) assert.equal(flatText(render(input)), input, input);
    },
    latexDisplayDollarsConverted() {
        // 雙錢號 $$\to$$ 整組換掉，不留前後各一個錢號；錢號數不成對的不算一組
        assert.equal(flatText(render('結果 $$\\to$$ 下一步')), '結果 → 下一步');
        assert.equal(flatText(render('結果 $$\\to$ 下一步')), '結果 $→ 下一步');
    }
};

function render(text) {
    const container = new Node('div');
    renderAiText(container, text);
    return container;
}
function flatText(node) {
    if (node.tagName === '#text') return node.textContent;
    if (node.children?.length) return node.children.map(flatText).join('');
    return node.textContent ?? '';
}

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知的案例：${name}`);
cases[name]();
console.log(`PASS ${name}`);
