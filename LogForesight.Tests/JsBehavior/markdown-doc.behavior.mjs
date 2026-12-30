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

const { renderAiText, aiPlainText, LATEX_SYMBOLS, LATEX_ESCAPES } = await import('../../LogForesight.Web/wwwroot/js/core/markdown-lite.js');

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
    },
    // 前後端共用的案例與對照表（後端在 AiOutputSanitizerTests 讀同一份）
    latexSharedCases() {
        const file = path.join(path.dirname(fileURLToPath(import.meta.url)), 'latex-cases.json');
        const { symbols, escapes, convert, keep } = JSON.parse(fs.readFileSync(file, 'utf8'));
        assert.deepEqual(LATEX_SYMBOLS, symbols);
        assert.deepEqual(LATEX_ESCAPES, escapes);
        assert.equal(convert.length + keep.length, 33);
        for (const { input, want } of convert) assert.equal(flatText(render(input)), want, input);
        for (const input of keep) {
            // 指令區塊可能直接接在項目符號後面，縮排以內文起點計
            const fence = input.match(/^([ \t]*(?:(?:[-*]|\d+[.)])[ \t]+)?)```[^\n]*\n([\s\S]*?)\n[ \t]*```/m);
            if (!fence) { assert.equal(flatText(render(input)), input, input); continue; }
            // 指令區塊：顯示出來的區塊內容要和原文一字不差（扣掉開頭那一行的縮排）
            const blocks = [];
            (function walk(n) { if (n.tagName === 'PRE') blocks.push(n.textContent); n.children?.forEach(walk); })(render(input));
            assert.deepEqual(blocks, [fence[2].split('\n').map(l => l.slice(fence[1].length)).join('\n')], input);
        }
    },
    // 整份說明書逐章比對號碼，且原文頂格的「-」不在編號項目裡
    helpChapterNumbersMatchSource() {
        const dir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../LogForesight.Web/HelpContent');
        const problems = [];
        for (const file of fs.readdirSync(dir).filter(f => f.endsWith('.md')).sort()) {
            const source = fs.readFileSync(path.join(dir, file), 'utf8').replaceAll('\r\n', '\n').split('\n');
            let fenced = false;
            const want = [], wantLines = [], topBullets = [];
            source.forEach((line, i) => {
                if (/^\s*```/.test(line)) { fenced = !fenced; return; }
                if (fenced) return;
                const n = line.match(/^\s*(\d+)[.)]\s+/);
                if (n) { want.push(Number(n[1])); wantLines.push(i + 1); }
                const b = line.match(/^[-*]\s+(.*)$/);
                if (b) topBullets.push(aiPlainText(b[1]));
            });
            const container = new Node('div');
            renderAiText(container, source.join('\n'), { asDocument: true });
            const got = [], nested = [];
            (function walk(node, inOrdered) {
                if (node.tagName === 'OL') {
                    node.children.forEach((li, k) => { got.push((node.start || 1) + k); li.children?.forEach(c => walk(c, true)); });
                    return;
                }
                if (node.tagName === 'UL' && inOrdered) node.children.forEach(li => nested.push(li.textContent));
                node.children?.forEach(c => walk(c, inOrdered));
            })(container, false);
            want.forEach((n, k) => { if (got[k] !== n) problems.push(`${file}:${wantLines[k]} 原文 ${n}、畫面 ${got[k]}`); });
            if (got.length !== want.length) problems.push(`${file} 編號數 原文 ${want.length}、畫面 ${got.length}`);
            for (const t of nested) if (topBullets.includes(t)) problems.push(`${file} 頂格項目併進了編號：${t}`);
        }
        assert.equal(problems.length, 0, `${problems.length} 處不同\n${problems.join('\n')}`);
    },
    listShapes() {
        const shape = text => describe(render(text));
        for (const indent of ['', ' ', '  ']) {
            const want = indent.length >= 2 ? 'ol1[li(甲 ul[li(子)])|li(乙)]' : 'ol1[li(甲)] ul[li(子)] ol2[li(乙)]';
            assert.equal(shape(`1. 甲\n${indent}- 子\n2. 乙`), want, `縮排 ${indent.length} 格`);
        }
        assert.equal(shape('- 甲\n      - 深\n        - 更深'), 'ul[li(甲 ul[li(深)|li(更深)])]', '只做一層');
        assert.equal(shape('1. 甲\n   ```\n   dir\n     /s\n   ```\n2. 乙'), 'ol1[li(甲 pre(dir\n  /s))|li(乙)]', '步驟底下的指令區塊');
        assert.equal(shape('1. 甲\n  1. 子一\n  2. 子二\n2. 乙'), 'ol1[li(甲 ol1[li(子一)|li(子二)])|li(乙)]', '縮排的編號');
        assert.equal(shape('1. 甲\n\n2. 乙'), 'ol1[li(甲)|li(乙)]', '隔空行');
        assert.equal(shape('1. 甲\n  續一\n2. 乙'), 'ol1[li(甲 br() 續一)|li(乙)]', '續行');
        assert.equal(shape('1. 甲\n\n1. 乙\n\n1. 丙'), 'ol1[li(甲)|li(乙)|li(丙)]', '每項都寫 1');
        assert.equal(shape('3. 丙\n4. 丁'), 'ol3[li(丙)|li(丁)]', '從 3 開始');
        assert.equal(shape('1. 甲\n2. 乙\n3. 丙\n\n1. 新'), 'ol1[li(甲)|li(乙)|li(丙)] ol1[li(新)]', '數到 3 之後又從 1 開始');
        assert.equal(shape('1. 甲\n\n  - 子\n2. 乙'), 'ol1[li(甲 ul[li(子)])|li(乙)]', '空行後接縮排的子項');
        assert.equal(shape('1. 甲\n\n  續一\n2. 乙'), 'ol1[li(甲 br() 續一)|li(乙)]', '空行後接續行');
        assert.equal(shape('1. 甲\n\n   ```\n   dir\n   ```\n\n2. 乙'), 'ol1[li(甲 pre(dir))|li(乙)]', '空行後接指令區塊');
        assert.equal(shape('- 甲\n\n  - 子'), 'ul[li(甲 ul[li(子)])]', '項目清單隔空行接子項');
        assert.equal(shape('1. 甲\n  - 子\n     深續\n2. 乙'), 'ol1[li(甲 ul[li(子 br() 深續)])|li(乙)]', '縮得比子項深的續行併進子項');
        assert.equal(shape('1. 甲\n    - 子\n  淺續\n2. 乙'), 'ol1[li(甲 ul[li(子)] br() 淺續)|li(乙)]', '沒有比子項深的續行併進上一層');
        assert.equal(shape('  - 甲\n  - 乙'), 'ul[li(甲)|li(乙)]', '整份清單一起內縮');
        assert.equal(shape('1. 甲\n- 注意\n2. 乙'), 'ol1[li(甲)] ul[li(注意)] ol2[li(乙)]', '頂格的「-」不併進步驟');
        const table = describe(render('1. 甲\n  | a | b |\n  |---|---|\n  | 1 | 2 |\n2. 乙'));
        assert.match(table, /^ol1\[li\(甲\)\] div\(table\(.*\)\) ol2\[li\(乙\)\]$/, '縮排的表格不算續行');
        assert.match(describe(render('1. 甲\n  ## 標題')), /^ol1\[li\(甲\)\] div\(標題\)$/, '縮排的標題不算續行');
        assert.equal(shape('1. 甲\n\n一般段落'), 'ol1[li(甲)] div(一般段落)', '清單後接段落');
        assert.equal(shape('```\n1. 不是清單\n| a |\n|---|\n# 不是標題'), 'pre(1. 不是清單\n| a |\n|---|\n# 不是標題)', '沒有結尾的反引號');
        assert.equal(shape('前言\n```sh\nls\n```\n後語'), 'div(前言) pre(ls) div(後語)', '段落遇到指令區塊要中斷');
    },
    // 子項各自帶指令或淺縮排說明時，畫面順序要和原文相同
    listKeepsSourceOrder() {
        const shape = text => describe(render(text));
        assert.equal(shape('1. 甲\n   - 子一\n     ```\n     a\n     ```\n   - 子二\n     ```\n     b\n     ```\n2. 乙'),
            'ol1[li(甲 ul[li(子一 pre(a))|li(子二 pre(b))])|li(乙)]', '指令留在自己的子項');
        assert.equal(shape('1. 甲\n   - 子一\n   ```\n   a\n   ```\n   - 子二\n   ```\n   b\n   ```'),
            'ol1[li(甲 ul[li(子一)] pre(a) ul[li(子二)] pre(b))]', '和子項同層的指令照原文順序');
        assert.equal(shape('1. 甲\n    - 子一\n  說明\n    - 子二'),
            'ol1[li(甲 ul[li(子一)] br() 說明 ul[li(子二)])]', '子項之間的淺縮排說明');
        // 子項每一項都寫「1.」又被同層的指令隔開：後面那一份接著前一份數
        assert.equal(shape('1. 甲\n   1. 子一\n   ```\n   a\n   ```\n   1. 子二\n   ```\n   b\n   ```\n   1. 子三'),
            'ol1[li(甲 ol1[li(子一)] pre(a) ol2[li(子二)] pre(b) ol3[li(子三)])]', '每項都寫 1 的子清單');
        assert.equal(shape('1. 甲\n   1. 子一\n   2. 子二\n  說明\n   5. 子五\n2. 乙\n   1. 子一'),
            'ol1[li(甲 ol1[li(子一)|li(子二)] br() 說明 ol5[li(子五)])|li(乙 ol1[li(子一)])]', '原文編號較大時照原文，換步驟重新算');
    },
    // 編號後面直接接三個反引號：這一項的內容就是指令區塊，不能把後面的步驟吞進去
    itemStartsWithFence() {
        const shape = text => describe(render(text));
        assert.equal(shape('1. ```powershell\nGet-Process\n   ```\n2. 回報'), 'ol1[li(pre(Get-Process))|li(回報)]');
        assert.equal(shape('1. ```powershell\n   dir\n     /s\n   ```\n2. 回報'), 'ol1[li(pre(dir\n  /s))|li(回報)]');
        assert.equal(shape('1. 甲\n   - ```\n     ls\n     ```\n   - 子二'), 'ol1[li(甲 ul[li(pre(ls))|li(子二)])]');
        assert.equal(shape('- ```\n  ls\n  ```\n- 乙'), 'ul[li(pre(ls))|li(乙)]');
    },
    // 固定種子產生的清單：畫面文字順序和原文相同，沒有反引號露出來
    randomListsKeepOrder() {
        let seed = 20261230;
        const next = n => { seed = (seed * 48271) % 2147483647; return seed % n; };
        const pick = list => list[next(list.length)];
        for (let round = 0; round < 300; round++) {
            const lines = [], want = [];
            const word = () => { want.push(`T${want.length}.`); return want.at(-1); };
            const block = indent => { lines.push(`${indent}\`\`\`sh`, `${indent}${word()}`, `${indent}\`\`\``); };
            const itemLine = (indent, marker) => {
                if (next(5) === 0) lines.push(`${indent}${marker} \`\`\`sh`, `${indent}   ${word()}`, `${indent}   \`\`\``);
                else lines.push(`${indent}${marker} ${word()}`);
            };
            const items = 1 + next(4);
            for (let n = 1; n <= items; n++) {
                itemLine('', pick([`${n}.`, `${n}.`, '-']));
                for (let k = next(6); k > 0; k--) {
                    if (next(6) === 0) lines.push('');
                    const kind = next(4);
                    if (kind === 0) itemLine(pick(['  ', '   ', '    ']), pick(['-', '1.']));
                    else if (kind === 1) block(pick(['', '  ', '   ', '     ', '       ']));
                    else lines.push(`${pick(['  ', '   ', '     ', '       '])}${word()}`);
                }
            }
            const source = lines.join('\n');
            const text = flatText(render(source));
            assert.deepEqual(text.match(/T\d+\./g) ?? [], want, source);
            assert(!text.includes('```'), source);
        }
    },
    // 整個指令寫在同一行的三個反引號是行內代碼，不是區塊開頭：指令不能不見，後面的內容不能被吞掉
    sameLineFence() {
        const shape = text => describe(render(text));
        assert.equal(shape('請執行：\n```ipconfig /all```\n然後回報結果。\n- 甲'),
            'div(請執行： br() code(ipconfig /all) br() 然後回報結果。) ul[li(甲)]');
        assert.equal(shape('1. 執行\n   ```ipconfig /all```\n2. 乙'), 'ol1[li(執行 br() code(ipconfig /all))|li(乙)]');
        const inline = '請執行 ```ipconfig /all``` 看結果';
        assert.equal(shape(inline), 'div(請執行  code(ipconfig /all)  看結果)');
        assert.equal(aiPlainText(inline), '請執行 ipconfig /all 看結果');
        // 真正的區塊不受影響
        assert.equal(shape('```powershell\nls\n```\n後語'), 'pre(ls) div(後語)');
        assert.equal(shape('  ```\n  ls\n  ```'), 'pre(ls)');
        assert.equal(shape('````\nls\n````'), 'pre(ls)');
        assert.equal(shape('```sh\nls'), 'pre(ls)');
    },
    htmlAsText() {
        const text = '<script>alert(1)</script>\n\n```\n<img src=x onerror=alert(1)>\n```\n- <b>粗</b>';
        assert.equal(describe(render(text)), 'div(<script>alert(1)</script>) pre(<img src=x onerror=alert(1)>) ul[li(<b>粗</b>)]');
    }
};

// 只看結構與文字：ol<起點>[li|li]、ul[…]、pre(…)、其餘 tag(…)
function describe(node) {
    const one = n => {
        if (n.tagName === '#text') return n.textContent;
        if (n.tagName === 'OL' || n.tagName === 'UL') return `${n.tagName.toLowerCase()}${n.tagName === 'OL' ? n.start || 1 : ''}[${n.children.map(li => `li(${join(li)})`).join('|')}]`;
        if (n.tagName === 'PRE') return `pre(${n.textContent})`;
        if (n.tagName === 'BR') return 'br()';
        return `${n.tagName.toLowerCase()}(${join(n)})`;
    };
    const join = n => n.children.length ? n.children.map(one).join(' ') : n.textContent;
    return node.children.map(one).join(' ');
}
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
