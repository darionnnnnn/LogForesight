/**
 * AI 產出文字的單一渲染入口（docs/archive/HISTORY.md S7）。
 *
 * AI 回覆常帶 `**粗體**`／`- 清單` 之類的 Markdown 語法，但畫面上一直是 textContent 原樣呈現
 * （星號原樣顯示）——這是刻意的安全設計：AI 產出不可信任為 HTML，過去沒有引入任何 Markdown
 * 轉換庫，因為那類庫多半支援連結/圖片/原始 HTML，等於重新打開 XSS 的門。
 *
 * 這裡只解析一個刻意收窄的安全子集：**粗體**、`行內代碼`、- / 1. 清單、# 開頭行（轉粗體行）、
 * 換行、GFM 風格表格（回饋十七輪批次G-4：AI 常用表格列數量/等級比較，原本整段被當純文字
 * 逐行印出，`|---|---|` 分隔列與 `|` 全部照原樣顯示，可讀性很差）。全程用
 * document.createElement／createTextNode 組 DOM，絕不使用 innerHTML——
 * 其餘語法（連結、圖片、原始 HTML 標籤）一律當純文字顯示，不會被解析成可執行內容；
 * 不合法的偽表格（無分隔列、或分隔列格式不對）退回段落渲染，不誤判。
 */

const HEADING_LINE = /^\s*#+\s+(.*)$/;
/** 清單項目：第 1 組縮排、第 2 組編號（「-」項目沒有）、第 3 組內文 */
const LIST_ITEM = /^(\s*)(?:[-*]|(\d+)[.)])\s+(.*)$/;
/** 指令區塊的開頭與結尾（有沒有縮排都算），第 1 組是縮排。同一行後面還有反引號的是行內代碼，不是區塊 */
const FENCE = /^(\s*)```+[^`]*$/;
/** 第 1 組粗體；行內代碼的第 2 組是定界（一個或三個反引號）、第 3 組是內容 */
const INLINE_TOKEN = /\*\*([^*]+)\*\*|(```|`)([^`]+)\2/g;
const TABLE_SEPARATOR_CELL = /^:?-{1,}:?$/;

/** 一列表格文字拆成儲存格：容忍有無外側 `|` 的兩種寫法，兩端各自的空白格移除 */
function splitTableRow(line) {
    let cells = line.split('|');
    if (cells.length > 1 && cells[0].trim() === '') cells = cells.slice(1);
    if (cells.length > 1 && cells[cells.length - 1].trim() === '') cells = cells.slice(0, -1);
    return cells.map(c => c.trim());
}

/** 分隔列（第二行）判定：每格都是 `---`／`:---`／`---:`／`:---:` 之類的純橫線 */
function isTableSeparatorLine(line) {
    if (!line.includes('|')) return false;
    const cells = splitTableRow(line);
    return cells.length > 0 && cells.every(c => TABLE_SEPARATOR_CELL.test(c));
}

/** 「新表格開頭」邊界用的嚴格版分隔列判定（終檢修正）：每格至少兩條橫線。
 * 表格「續行」迴圈要中斷於下一個表格的分隔列（見呼叫端），但 GFM 的分隔格語法容許單一
 * 橫線，`| - | - |` 這種常見的「佔位資料列」會被寬鬆版誤判成分隔列——中斷發生在錯的地方，
 * 一個表格被拆成兩半、前一列還被誤升成第二個表格的表頭。實務上的 markdown 產生器
 * （含 AI 輸出）分隔列幾乎都寫 `---`，佔位格幾乎都是單一 `-`，用「至少兩條橫線」區分兩者；
 * 表格「開頭」判定維持寬鬆版不變（單橫線分隔列開新表格仍是合法 GFM，兩處語意不同）。 */
function isStrictTableSeparatorLine(line) {
    if (!line.includes('|')) return false;
    const cells = splitTableRow(line);
    return cells.length > 0 && cells.every(c => /^:?-{2,}:?$/.test(c));
}

/** 判斷這行「去除行內代碼」後是否還算含 `|`（體檢輪修正）：行內代碼裡的管線符號
 * （如 `netstat -an | grep ESTABLISH` 這種指令範例）不該被當成表格儲存格分隔——
 * 否則表格後面緊接著（無空白行分隔）這種散文行會被誤吞成表格的資料列，行內代碼也被
 * 從中間切斷。只用於「這行算不算表格行」的判定，不影響 splitTableRow 實際切格的行為
 * （已確認是表格行之後，儲存格裡的行內代碼仍走 appendInline 正常解析）。 */
function hasPipeOutsideCode(line) {
    return line.replace(/`[^`]*`/g, '').includes('|');
}

/**
 * AI 偶爾仍會輸出 LaTeX 數學式（$\rightarrow$、$01:02\text{:}09$ 之類）。同一行成對的 $…$ 內有反斜線指令、
 * 且每個指令都認得時，解開包裹、換成對應字元、拿掉 $；認不得的指令、金額（$100）、電腦帳號與管理共用
 * （結尾的 $）一律整段原樣。行內代碼與指令區塊裡的內容不轉。
 * 伺服器端同一套規則在 AiOutputSanitizer（共用案例與對照表：LogForesight.Tests/JsBehavior/latex-cases.json）。
 */
export const LATEX_SYMBOLS = {
    rightarrow: '→', to: '→', leftarrow: '←', gets: '←', Rightarrow: '⇒', Leftarrow: '⇐', leftrightarrow: '↔',
    uparrow: '↑', downarrow: '↓', leq: '≤', le: '≤', geq: '≥', ge: '≥', neq: '≠', ne: '≠',
    approx: '≈', times: '×', pm: '±', cdot: '·'
};
const LATEX_INLINE = /(\$\$?)\s*\\([A-Za-z]+)\s*\1/g;

export const LATEX_ESCAPES = { '%': '%', '_': '_', ',': ' ', ' ': ' ' };
const LATEX_WRAP = /\\(?:text|mathrm)\{([^{}]*)\}/g;
const LATEX_TOKEN = /\\(?:text|mathrm)\{([^{}]*)\}|\\([A-Za-z]+|.)/g;
// 開頭 $ 前不是英數字或反斜線（電腦帳號、管理共用以 $ 結尾），內側不貼空白，結尾 $ 後不是英數字或底線（$LASTEXITCODE）。
// 前一個字元用擷取的，不用「往回看」的寫法：Safari 16.4 以前不認得，整支模組會載不起來
const LATEX_PAIR = /(^|[^A-Za-z0-9\\])(\$\$?)(?![\s$])(?=[^$]*\\)([^$]*[^$\s])\2(?![A-Za-z0-9_])/g;

function convertLatexPair(whole, before, _dollars, body) {
    // 包裹以外出現非 ASCII：是一般文字剛好夾在兩個錢號中間，不是數學式
    if (/[^\x20-\x7e]/.test(body.replace(LATEX_WRAP, ''))) return whole;
    const text = body.replace(LATEX_TOKEN, (m, wrapped, name) =>
        wrapped !== undefined ? wrapped.replace(/\\([%_])/g, '$1') : LATEX_SYMBOLS[name] ?? LATEX_ESCAPES[name] ?? m);
    return /[\\{}]/.test(text) ? whole : before + text;
}

function replaceLatexSymbols(text) {
    return text.replace(LATEX_PAIR, convertLatexPair)
        .replace(LATEX_INLINE, (whole, _dollars, name) => LATEX_SYMBOLS[name] ?? whole);
}

/** 一行文字中的 **粗體** 與 `行內代碼` 拆成節點附加到 target；其餘文字原樣 createTextNode（先換掉已知的 LaTeX 符號） */
function appendInline(target, line) {
    INLINE_TOKEN.lastIndex = 0;
    let lastIndex = 0;
    let match;

    while ((match = INLINE_TOKEN.exec(line)) !== null) {
        if (match.index > lastIndex) {
            target.appendChild(document.createTextNode(replaceLatexSymbols(line.slice(lastIndex, match.index))));
        }

        if (match[1] !== undefined) {
            const strong = document.createElement('strong');
            strong.textContent = replaceLatexSymbols(match[1]);
            target.appendChild(strong);
        } else {
            const code = document.createElement('code');
            code.textContent = match[3];
            target.appendChild(code);
        }

        lastIndex = INLINE_TOKEN.lastIndex;
    }

    if (lastIndex < line.length) {
        target.appendChild(document.createTextNode(replaceLatexSymbols(line.slice(lastIndex))));
    }
}

/** 縮排兩格以上（或 Tab）：清單項目底下的內容 */
const INDENTED = /^(?: {2,}|\t)/;

const isTableStart = (lines, i) =>
    hasPipeOutsideCode(lines[i]) && i + 1 < lines.length && isTableSeparatorLine(lines[i + 1]);

/**
 * 三個反引號之間原樣放進 pre>code（去掉和開頭那一行一樣多的縮排）；沒有結尾就到文字結束。回傳下一行索引。
 * indent：開頭接在項目符號後面時，是項目內文的起點。
 */
function appendCodeBlock(target, lines, start, indent = lines[start].search(/\S/)) {
    const body = [];
    let i = start + 1;
    for (; i < lines.length && !FENCE.test(lines[i]); i++) {
        body.push(lines[i].slice(Math.min(indent, lines[i].search(/\S|$/))));
    }
    const pre = document.createElement('pre');
    pre.className = 'lf-code-block';
    const code = document.createElement('code');
    code.textContent = body.join('\n');
    pre.appendChild(code);
    target.appendChild(pre);
    return i + 1;
}

/** 併進上一項的續行：縮排的一般文字。縮排的表格與標題照區塊處理，否則會被吞成一段文字 */
const isContinuation = (lines, i) =>
    INDENTED.test(lines[i]) && !HEADING_LINE.test(lines[i]) && !isTableStart(lines, i);

/**
 * 一份清單（含最多一層子清單、指令區塊與續行），回傳下一行索引。判斷順序見 docs/WEB-SPEC.md §9.9c。
 * 編號清單以第一項的數字為起點；頂格「-」與編號各自成一份。
 */
function appendList(container, lines, start, asDocument) {
    const newList = (match, compact) => {
        const list = document.createElement(match[2] ? 'ol' : 'ul');
        if (!asDocument) list.className = `${compact ? 'mb-0' : 'mb-2'} ps-3`;
        if (match[2] && Number(match[2]) !== 1) list.start = Number(match[2]);
        return list;
    };
    // 項目內文就是三個反引號時，它是這一項指令區塊的開頭；next 是這一項用掉之後的下一行
    const addItem = (list, match, index) => {
        const li = document.createElement('li');
        list.appendChild(li);
        const text = match[3];
        if (FENCE.test(text)) return { li, next: appendCodeBlock(li, lines, index, lines[index].length - text.length) };
        appendInline(li, text);
        return { li, next: index + 1 };
    };

    const first = lines[start].match(LIST_ITEM);
    const ordered = Boolean(first[2]);
    const list = newList(first, false);
    container.appendChild(list);

    let item = null;      // 目前這一個頂層項目
    let sub = null;       // 它底下的子清單
    let subItem = null;
    let subIndent = 0;
    let numberedSub = null;   // 這一項底下最後一份編號子清單，與寫在原文裡的最大編號
    let subHighest = 0;
    let highest = 0;      // 寫在原文裡的最大編號

    let i = start;
    while (i < lines.length) {
        const line = lines[i];
        const indented = INDENTED.test(line);

        if (line.trim() === '') {
            const next = lines[i + 1] ?? '';
            const m = next.match(LIST_ITEM);
            // 隔一個空行：後面還是編號、或是縮排在這一項底下的內容（子項、指令區塊、續行），視為同一份
            const same = (ordered && m?.[2]) || (next.trim() !== '' && isContinuation(lines, i + 1));
            if (!same) break;
            i++;
            continue;
        }

        // 比子項深的內容屬於子項；否則屬於這一項，之後的子項另起一份清單，畫面順序才和原文相同
        const owner = () => {
            if (subItem && line.search(/\S/) > subIndent) return subItem;
            sub = subItem = null;
            return item;
        };

        if (FENCE.test(line)) {
            if (!indented || !item) break;
            i = appendCodeBlock(owner(), lines, i);
            continue;
        }

        const m = line.match(LIST_ITEM);
        // 要比第一項深才是子項：整份清單一起內縮時，同一層的下一項仍是同一層
        if (m && indented && item && m[1].length > first[1].length) {
            if (!sub || (sub.tagName === 'OL') !== Boolean(m[2])) {
                sub = newList(m, true);
                // 被指令或說明隔開、原文編號又沒有比前一份大（每項都寫「1.」）：接著前一份數
                if (m[2] && numberedSub && Number(m[2]) <= subHighest)
                    sub.start = (numberedSub.start || 1) + numberedSub.children.length;
                item.appendChild(sub);
            }
            if (m[2]) {
                numberedSub = sub;
                subHighest = Math.max(subHighest, Number(m[2]));
            }
            ({ li: subItem, next: i } = addItem(sub, m, i));
            subIndent = m[1].length;
            continue;
        } else if (m) {
            if (Boolean(m[2]) !== ordered) break;
            const number = Number(m[2] ?? 0);
            // 數到 2 以上又寫「1.」是新的一份（每項都寫 1 的清單最大值一直是 1，不受影響）
            if (item && number === 1 && highest >= 2) break;
            highest = Math.max(highest, number);
            ({ li: item, next: i } = addItem(list, m, i));
            sub = subItem = numberedSub = null;
            subHighest = 0;
            continue;
        } else if (item && isContinuation(lines, i)) {
            const target = owner();
            target.appendChild(document.createElement('br'));
            appendInline(target, line.trim());
        } else {
            break;
        }
        i++;
    }
    return i;
}

/** 文件模式下以「注意：」開頭的段落（含粗體寫法）改成提示框，讓非 IT 讀者一眼看到要小心的事 */
const NOTE_LINE = /^\s*(\*\*)?注意：/;

/**
 * 逐行分块：# 標題行／- 或 1. 清單／段落（連續一般行以 <br> 相接，貼近原本 pre-wrap 的視覺效果）。
 * asDocument（操作說明書）：標題改成語意 h3、段落用 p、清單不帶 Bootstrap 間距 class（交給 .lf-doc 排版），
 * 「注意：」段落加提示框 class。AI 回覆等其他呼叫端維持預設的緊湊呈現。
 */
function renderBlocks(container, text, asDocument = false) {
    const lines = text.replace(/\r\n/g, '\n').split('\n');
    let i = 0;

    while (i < lines.length) {
        const line = lines[i];

        if (line.trim() === '') { i++; continue; }

        // 表格：目前行含 `|` 且下一行是分隔列（--- 之類）才判定為表格開頭——單純一行含 `|`
        // 的散文（如路徑、管線指令）不會有這種分隔列跟著，不會被誤判
        if (isTableStart(lines, i)) {
            const headerCells = splitTableRow(line);
            i += 2;
            const bodyRows = [];
            // 續行也要中斷於「下一行其實是另一個表格的開頭」（體檢輪修正）：兩個 GFM 表格
            // 中間沒有空白行分隔時，起點判定的防呆邏輯要在這裡對稱套用一次，否則第二個表格
            // 的表頭會被吞成第一個表格的普通資料列、分隔列會被當字面文字顯示成 ---。
            // 這裡用「嚴格版」分隔列判定（見 isStrictTableSeparatorLine）：`| - | - |` 這種
            // 單橫線佔位資料列不該觸發中斷，否則表格會被拆成兩半（終檢修正）。
            while (
                i < lines.length && lines[i].trim() !== '' && hasPipeOutsideCode(lines[i]) &&
                !(i + 1 < lines.length && isStrictTableSeparatorLine(lines[i + 1]))
            ) {
                bodyRows.push(splitTableRow(lines[i]));
                i++;
            }

            const wrap = document.createElement('div');
            wrap.className = 'table-responsive mb-2';
            const table = document.createElement('table');
            table.className = 'table table-sm table-bordered align-middle mb-0';

            const thead = document.createElement('thead');
            const headTr = document.createElement('tr');
            headerCells.forEach(cellText => {
                const th = document.createElement('th');
                appendInline(th, cellText);
                headTr.appendChild(th);
            });
            thead.appendChild(headTr);
            table.appendChild(thead);

            const tbody = document.createElement('tbody');
            bodyRows.forEach(cells => {
                const tr = document.createElement('tr');
                cells.forEach(cellText => {
                    const td = document.createElement('td');
                    appendInline(td, cellText);
                    tr.appendChild(td);
                });
                tbody.appendChild(tr);
            });
            table.appendChild(tbody);

            wrap.appendChild(table);
            container.appendChild(wrap);
            continue;
        }

        const heading = line.match(HEADING_LINE);
        if (heading) {
            const div = document.createElement(asDocument ? 'h3' : 'div');
            div.className = asDocument ? 'lf-doc__heading' : 'fw-semibold mb-1';
            appendInline(div, heading[1]);
            container.appendChild(div);
            i++;
            continue;
        }

        if (FENCE.test(line)) {
            i = appendCodeBlock(container, lines, i);
            continue;
        }

        if (LIST_ITEM.test(line)) {
            i = appendList(container, lines, i, asDocument);
            continue;
        }

        const para = document.createElement(asDocument ? 'p' : 'div');
        para.className = !asDocument ? 'mb-1' : NOTE_LINE.test(line) ? 'lf-doc__note' : '';
        let first = true;
        while (i < lines.length) {
            const current = lines[i];
            // 表格開頭也要中斷段落（同上方表格判定的條件）——不然「前情提要」這種散文開頭
            // 後面接的表格會被吞進同一個段落當純文字印出，永遠走不到表格解析
            if (current.trim() === '' || HEADING_LINE.test(current) ||
                LIST_ITEM.test(current) || FENCE.test(current) || isTableStart(lines, i)) break;
            if (!first) para.appendChild(document.createElement('br'));
            appendInline(para, current);
            first = false;
            i++;
        }
        container.appendChild(para);
    }
}

/**
 * 渲染 AI 產出文字：清空 container，選填徽章（沿用各頁既有的 lf-badge 視覺語言），
 * 內文以上述安全子集解析後組 DOM 附加。取代各頁各自的 textContent／innerHTML 拼法。
 *
 * @param {HTMLElement} container
 * @param {string} text
 * @param {{ badge?: string, badgeClassName?: string, asDocument?: boolean }} [options]
 *        asDocument：操作說明書的文件排版（語意標題、段距、提示框，見樣式表 .lf-doc）
 */
export function renderAiText(container, text, { badge, badgeClassName = 'lf-badge lf-badge--secondary', asDocument = false } = {}) {
    container.replaceChildren();
    container.classList.toggle('lf-doc', asDocument);

    if (badge) {
        const badgeEl = document.createElement('span');
        badgeEl.className = badgeClassName;
        badgeEl.textContent = badge;
        container.appendChild(badgeEl);
    }

    renderBlocks(container, text ?? '', asDocument);
}

/**
 * 行內版：只解析 **粗體** 與 `行內代碼`，不產生區塊元素——給「AI 文字是一行、旁邊還要接
 * 其他行內元素（如下鑽連結）」的場合用（儀表板今日焦點的清單項）。換行當空白處理。
 *
 * @param {HTMLElement} target 附加目標（不清空既有內容，由呼叫端決定結構）
 * @param {string} text
 */
export function renderAiInline(target, text) {
    appendInline(target, (text ?? '').replace(/\s*\n\s*/g, ' '));
}

/** 純文字版：只放得下字串的地方（清單欄、滑過提示、CSV）用。規則和畫面同一份，粗體與行內代碼只留文字 */
export function aiPlainText(text) {
    const box = document.createElement('span');
    renderAiInline(box, text);
    return box.textContent;
}
