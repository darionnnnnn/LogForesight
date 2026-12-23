/**
 * 每日分析的對話焦點（詢問 AI 的「指定問題」）：焦點標籤列，加上就地展開的勾選清單。
 *
 * 焦點由伺服器驗證，這裡只負責顯示與回報選了哪些；對話外殼（core/ai-assistant.js）保管目前的焦點。
 */
import { button } from '../core/ui.js';
import { severityName } from '../core/format.js';

const MAX_FOCUS = 4;   // 與後端 ChatFocusResolver 的焦點上限一致
const PICKER_ID = 'lf-focus-picker';

/** getIssues()：目前看得到的重點問題；每次展開清單時才讀，篩選改變後自然是新的清單 */
export function issueFocus(getIssues) {
    return {
        /** 掛進容器，回傳 { update({ items, locked }) }；使用者改了焦點時呼叫 onChange(items) */
        mount(container, { onChange }) {
            let items = [];
            let locked = false;
            let pickButton = null;
            let open = false;

            const bar = document.createElement('div');
            bar.className = 'lf-focus-bar';
            bar.setAttribute('role', 'group');
            bar.setAttribute('aria-label', '焦點問題');
            const picker = document.createElement('div');
            picker.id = PICKER_ID;
            picker.className = 'lf-focus-picker d-none';
            picker.setAttribute('role', 'group');
            picker.setAttribute('aria-label', '指定問題');
            picker.dataset.primaryScope = '';
            // 清單內按 Esc 等同取消；在這裡攔下，不讓外層把整個對話收起
            picker.addEventListener('keydown', event => {
                if (event.key !== 'Escape' || !open) return;
                event.preventDefault();
                event.stopPropagation();
                closePicker(true);
            });
            container.replaceChildren(bar, picker);

            function change(next) {
                items = next;
                onChange(items);
            }

            /** 每個焦點一顆標籤（附「×」）；沒有焦點時說明系統會自己判斷；列尾是「指定問題」 */
            function renderBar() {
                bar.replaceChildren(...items.map(chip));
                if (items.length === 0) {
                    const empty = document.createElement('span');
                    empty.className = 'lf-text-meta';
                    empty.textContent = '未指定，系統會依提問判斷';
                    bar.appendChild(empty);
                }
                pickButton = button('指定問題', { className: 'lf-focus-pick', disabled: locked, onClick: openPicker });
                pickButton.setAttribute('aria-expanded', String(open));
                pickButton.setAttribute('aria-controls', PICKER_ID);
                bar.appendChild(pickButton);
            }

            function chip(item) {
                const node = document.createElement('span');
                node.className = 'lf-badge lf-badge--primary lf-focus-chip';
                const label = document.createElement('span');
                label.textContent = item.label;
                const remove = document.createElement('button');
                remove.type = 'button';
                remove.className = 'lf-focus-chip__remove';
                remove.textContent = '×';
                remove.setAttribute('aria-label', `移除焦點：${item.label}`);
                remove.disabled = locked;
                remove.addEventListener('click', () => {
                    if (locked) return;
                    change(items.filter(other => other.issueKey !== item.issueKey));
                    renderBar();
                    pickButton.focus();   // 原本聚焦的「×」已經不在了
                });
                node.append(label, remove);
                return node;
            }

            /**
             * 已是焦點者預設勾選，最多 4 個；按「套用」才改焦點，「取消」、Esc、再按一次「指定問題」都不改。
             * 不在清單中的既有焦點（例如被嚴重度篩選藏起來的）原樣保留並計入上限。
             */
            function openPicker() {
                if (locked) return;
                if (open) {
                    closePicker(true);
                    return;
                }
                const issues = getIssues();
                const current = new Set(items.map(item => item.issueKey));
                const listed = new Set(issues.map(issue => issue.issueKey));
                const kept = items.filter(item => !listed.has(item.issueKey));

                const list = document.createElement('div');
                list.className = 'lf-focus-picker__list';
                const rows = issues.map((issue, index) => {
                    const row = document.createElement('div');
                    row.className = 'form-check';
                    const box = document.createElement('input');
                    box.type = 'checkbox';
                    box.className = 'form-check-input';
                    box.id = `lf-focus-pick-${index}`;
                    box.checked = current.has(issue.issueKey);
                    box.addEventListener('change', limitChoices);
                    const label = document.createElement('label');
                    label.className = 'form-check-label';
                    label.setAttribute('for', box.id);
                    label.textContent = `${issue.sourceEventLabel}（${severityName(issue.severity)}）`;
                    row.append(box, label);
                    list.appendChild(row);
                    return { box, issue };
                });
                if (rows.length === 0) {
                    const none = document.createElement('div');
                    none.className = 'lf-text-meta';
                    none.textContent = '目前沒有可指定的問題。';
                    list.appendChild(none);
                }

                function limitChoices() {
                    const full = rows.filter(row => row.box.checked).length >= MAX_FOCUS - kept.length;
                    for (const row of rows) row.box.disabled = full && !row.box.checked;
                }
                limitChoices();

                const actions = document.createElement('div');
                actions.className = 'lf-focus-picker__actions';
                if (rows.length > 0) {
                    actions.appendChild(button('套用', {
                        variant: 'primary',
                        onClick: () => {
                            if (locked) return;
                            change([...kept, ...rows.filter(row => row.box.checked)
                                .map(row => ({ issueKey: row.issue.issueKey, label: row.issue.sourceEventLabel }))]);
                            closePicker(true);
                        }
                    }));
                }
                const cancel = button('取消', { onClick: () => closePicker(true) });
                actions.appendChild(cancel);

                picker.replaceChildren(list, actions);
                picker.classList.remove('d-none');
                open = true;
                renderBar();
                (rows[0]?.box ?? cancel).focus();
            }

            /** restoreFocus：鍵盤焦點回到「指定問題」 */
            function closePicker(restoreFocus) {
                picker.replaceChildren();
                picker.classList.add('d-none');
                open = false;
                renderBar();
                if (restoreFocus) pickButton.focus();
            }

            renderBar();
            return {
                update(next) {
                    if (next.items === items && next.locked === locked) return;
                    ({ items, locked } = next);
                    if (open) closePicker(false);
                    else renderBar();
                }
            };
        }
    };
}
