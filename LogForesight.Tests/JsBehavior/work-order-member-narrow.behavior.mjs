/**
 * 交辦單成員表的窄螢幕版面：576px 以下只留主機欄，狀態、期限與附註接在主機名稱下方。
 * 切出 production 的 renderMembers 與欄位函式執行，只替換表格與分頁元件；由 WorkOrderMemberNarrowBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';
import { read, extract, all, textOf } from './load-reply-modal.mjs';

const source = read('pages', 'work-order-detail.js');
const NARROW_HIDDEN = ['d-none', 'd-sm-table-cell'];

function columnsFor(items) {
    const dom = installDom();
    const { roleText, metaLine, disclosure } = loadElements(dom);
    document.createDocumentFragment = () => dom.newElement('#fragment');
    const statusBadge = text => { const span = dom.newElement('span'); span.textContent = text; return span; };
    let columns = null;
    const parts = ['function renderMemberHostCell(', 'function memberDueContent(', 'function memberNoteContent(',
        'function memberNarrowLine(', 'function renderMembers('].map(d => extract(source, d)).join('\n');
    const render = new Function('appUrl', 'roleText', 'metaLine', 'disclosure', 'statusBadge', 'formatDate', 'formatDateTime',
        'memberStatusCell', 'memberStatusSelect', 'currentDetail', 'memberNoteEl', 'loadedMemberHosts', 'renderTable', 'memberEmptyState',
        'membersContainer', 'memberHostName', 'memberPagerContainer', 'renderPagination', 'updateSplitBtn', 'updateReplyBtn',
        `let lastMemberData, currentMemberItems;\n${parts}\nreturn renderMembers;`)(
        p => '/lf' + p, roleText, metaLine, disclosure, statusBadge, d => String(d).slice(0, 10), d => String(d).slice(0, 16),
        item => statusBadge(`狀態:${item.status}`), { value: 'active' }, { viewerCanReply: false }, dom.newElement('div'), new Map(),
        (_, options) => { columns = options.columns; }, () => ({}),
        dom.newElement('div'), '', dom.newElement('div'), () => {}, () => {}, () => {});
    render({ items, total: items.length, page: 1, pageSize: 20 });
    return Object.fromEntries(columns.map(c => [c.title, c]));
}

const member = extra => ({ caseId: 'c1', hostId: 5, hostName: 'SRV-1', firstLinkedDate: '2026-12-01', lastLinkedDate: '2026-12-02', ...extra });
const narrowLine = node => all(node).find(n => String(n.className).split(' ').includes('d-sm-none')) ?? null;

const cases = {
    onlyHostColumnStaysOnNarrow() {
        const columns = columnsFor([member()]);
        for (const title of ['狀態', '期限', '期間', '附註']) {
            for (const name of NARROW_HIDDEN) assert.ok(columns[title].className.split(' ').includes(name), `${title} 缺 ${name}`);
        }
        assert.ok(!columns['主機'].className.includes('d-none'));
        assert.ok(!columns['主機'].truncate, '整格省略會把窄螢幕的期限與附註截掉');
        assert.ok(columns['主機'].className.split(' ').includes('lf-truncate-sm'));
    },

    narrowLineCarriesDueOverdueAndNotes() {
        const item = member({ dueDate: '2026-12-20T00:00:00', overdue: true, note: '等料', status: 'escalated', relatedWorkOrderId: 9,
            prtgEvidence: { recordDate: '2026-12-01', summary: '磁碟', quality: '良好' } });
        const columns = columnsFor([item]);
        const cell = columns['主機'].render(item);
        const line = narrowLine(cell);
        assert.ok(line, '主機格要有窄螢幕摘要行');
        for (const part of ['狀態:escalated', '期限', '2026-12-20', '逾期', '上報原因', '等料', '#9', 'PRTG 建案證據']) assert.ok(textOf(line).includes(part), part);
        assert.ok(all(line).some(n => n.tagName === 'A' && n.href === '/lf/work-orders/9'), '隱藏欄裡的關聯單連結要保留');
        assert.ok(all(line).some(n => n.tagName === 'BUTTON'), '佐證的展開鈕要保留');
        assert.ok(!textOf(line).includes('2026-12-02'), '期間不接到主機下方');
        const link = all(cell).find(n => n.tagName === 'A' && n.textContent === 'SRV-1');
        assert.equal(link.title, 'SRV-1', '寬螢幕省略時的提示只有主機名');
    },

    narrowLineOmitsMissingValues() {
        const empty = member();
        const columns = columnsFor([empty]);
        const bare = textOf(narrowLine(columns['主機'].render(empty)));
        assert.equal(bare, '狀態:undefined', '沒有期限與附註時只有狀態');
        assert.equal(narrowLine(columns['主機'].render(empty)).children.length, 1, '沒有附註時不留空區塊');
        assert.ok(textOf(columns['附註'].render(empty)).includes('—'), '寬螢幕附註欄照樣顯示 —');
        const dueOnly = member({ dueDate: '2026-12-30T00:00:00' });
        const line = narrowLine(columns['主機'].render(dueOnly));
        assert.ok(textOf(line).includes('2026-12-30'));
        assert.ok(!textOf(line).includes('逾期'));
        assert.ok(!textOf(line).includes('—'));
    }
,

    async replyPickerKeepsStatusUnderHostOnNarrow() {
        const dom = installDom();
        const { roleText } = loadElements(dom);
        const picker = read('pages', 'reply-host-picker.js').replace(/^import [\s\S]*?;$/gm, '').replace(/^export /gm, '');
        let columns = null;
        const createHostPicker = new Function('createPageSelection', 'renderTable', 'renderPagination', 'button', 'createSeqGuard', 'roleText', 'statusBadgeMeta',
            `${picker}\nreturn createHostPicker;`)(
            () => ({ selected: new Map(), sync() {}, renderBar() {} }),
            (_, options) => { columns = options.columns; }, () => {}, () => dom.newElement('button'),
            () => ({ next: () => 1, isCurrent: () => true }), roleText, s => ({ label: `狀態:${s}` }));
        await createHostPicker({ load: async () => ({ items: [{ caseId: 'c1', hostName: 'SRV-1', status: 'observing' }], total: 1, page: 1 }) }).open();
        const [, host, status] = columns;
        for (const name of NARROW_HIDDEN) assert.ok(status.className.split(' ').includes(name), name);
        const line = narrowLine(host.render({ hostName: 'SRV-1', status: 'observing' }));
        assert.ok(line, '主機格要帶窄螢幕的狀態');
        assert.equal(textOf(line), '狀態:observing');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知的案例：${name}`);
try {
    await cases[name]();
    console.log(`PASS ${name}`);
} catch (error) {
    console.error(`FAIL ${name}: ${error.stack || error.message}`);
    process.exitCode = 1;
}
