# LogForesight 設計系統 v3

> 除非必要否則不要讀取 docs/archive/ 內容，避免浪費 token。

視覺改版依據文件。本文件是樣式表（`wwwroot/css/` 四層）token 區、共用元件層（ui.js／format.js／charts.js）與版面骨架的**單一設計依據**；與 WEB-SPEC §8 互補——§8 管架構規範（分層、白名單、驗收條目），本文件管視覺語彙的具體取值與理由。

## 1. 產生方式與定位

- 依據 [nextlevelbuilder/ui-ux-pro-max-skill](https://github.com/nextlevelbuilder/ui-ux-pro-max-skill)（MIT）的設計智能資料庫產生：以「security log analysis enterprise dashboard」「enterprise log analytics admin dashboard professional clean light data-dense」等情境檢索其 84 種 UI 風格、192 色盤、74 組字型配對與 UX 指南後收斂。skill 僅在開發期作為檢索工具，**不進出貨產物、不引入任何執行期依賴**，符合 WEB-SPEC §8.1 憲章。
- 風格定位：**Data-Dense Dashboard（BI/Analytics）× Swiss 極簡**——資料密度優先、低彩度中性底、明確層級、剋制動效。skill 對此風格的定義：「Multiple charts/widgets, data tables, KPI cards, minimal padding, grid layout, space-efficient, maximum data visibility」。
- 色彩策略：**深企業藍（deep enterprise blue）主色 + 琥珀（amber）強調色**。skill「Analytics Dashboard」色盤原型：Blue data + amber highlights，語意是「藍＝資料與信任、琥珀＝需要注意的亮點」，與資安日誌產品的「大多正常、少數要看」的資訊結構吻合。
- 深色模式：未提供（淺色打磨到位後另案評估）。

## 2. 色彩 token（v1 → v2 對照）

### 品牌色

| token | v1（靛藍） | v2（企業藍） | 說明 |
|---|---|---|---|
| `--lf-primary` | `#4f46e5` | `#1e40af` | blue-800，更沉穩、對比更高（白字 8.7:1） |
| `--lf-primary-dark` | `#4338ca` | `#1e3a8a` | hover/active 深化 |
| `--lf-primary-hover` | `#6366f1` | `#2563eb` | 亮態（深色底上的 hover） |
| `--lf-primary-soft` | `#eef2ff` | `#eff6ff` | 淡底（選中列、active chip） |
| `--lf-primary-soft-border` | `#dfe3fb` | `#dbeafe` | 淡底配框 |
| `--lf-primary-text` | `#3730a3` | `#1e3a8a` | 淡底上的深字 |
| `--lf-accent`（新增） | — | `#d97706` | 琥珀強調：KPI 亮點、需注意標記。剋制使用，一畫面至多一處群組 |
| `--lf-accent-soft`（新增） | — | `#fef3e2` | |
| `--lf-accent-text`（新增） | — | `#92400e` | |

### 中性色階與版面

- `--lf-gray-50` ~ `--lf-gray-900`：除 `--lf-gray-200` 由 `#e5e9f0` 對齊為 slate-200 `#e2e8f0`
  （與 `--lf-border` 同值，消除「幾乎一樣的兩個 200」）外**皆不變**（既有 cool slate 即
  Tailwind slate，與新藍同溫層）。
- 版面色：

| token | v1 | v2 | 說明 |
|---|---|---|---|
| `--lf-sidebar-bg` | `#161d2e` | `#0c1527` | 深海軍藍，與主色同族；比內容區深得多，側欄與工作區一眼分開 |
| `--lf-sidebar-fg` | `#a9b4c7` | `#9fb0cc` | 隨底色微調 |
| `--lf-sidebar-fg-strong` | `#f1f4fa` | 不變 | |
| `--lf-sidebar-section` | `#6f7c93` | `#9fb0cc` | 與 `--lf-sidebar-fg` 同值，在 `--lf-sidebar-bg` 上對比 7.6:1（WCAG AA 要求 4.5:1）；分組標題的層級靠大寫、字距、字級與 600 字重表現 |
| `--lf-sidebar-active-bg` | `rgba(99,102,241,.22)` | `rgba(255,255,255,.08)` | 選中項淡底；另有 `--lf-sidebar-active-bar`（`#6b9bff`）左側 3px 細條，灰階下也看得出選中 |
| `--lf-sidebar-hover-bg` | 不變 | 不變 | |
| `--lf-content-bg` | `#f6f7fb` | `#f4f5f7` | 頁底：底色階梯（頁底 → 面板 → 凹槽）的第一階，與白色面板對比 1.09 |
| `--lf-card-bg` | `#ffffff` | 不變 | 面板 |
| `--lf-sunken` | — | `#eef0f3` | 凹槽：分段控制的軌道、停用按鈕、進度條的軌道 |
| `--lf-panel-ring` | — | `0 0 0 1px var(--lf-border), 0 1px 2px …` | 面板外環：面板用透明 1px 邊框（強制色彩模式下仍有輪廓）加這圈細環，不用實線邊框 |
| `--lf-border` | `#e5e9f0` | `rgba(15, 23, 42, .10)` | 細線由文字色的透明度推出，放在任何淡底上都同一個濃度 |
| `--lf-border-strong` | `#d5dbe6` | `rgba(15, 23, 42, .18)` | 較強的細線：輸入框、髮絲邊按鈕 |
| `--lf-text` | `#1e293b` | `#0f172a` | slate-900，資料密集畫面拉高正文對比（16.9:1） |
| `--lf-text-muted` | `#64748b` | `#5b6678` | 次要文字：對白底 5.9:1、對頁底 5.4:1 |

### 語意色（名稱固定不可改，charts.js 執行期讀取；只調色值）

| token | v1 | v2 | 說明 |
|---|---|---|---|
| `--lf-risk-high` | `#dc2626` | 不變 | 紅的語意無需動 |
| `--lf-risk-mid` | `#f59e0b` | `#d97706` | 與 accent 統一為 WCAG 調整後琥珀（白底上 3:1↑） |
| `--lf-risk-mid-soft/-text` | `#fef4e2` / `#92400e` | 不變 | |
| `--lf-risk-low` | `#64748b` | 不變 | |
| `--lf-severity-high` | `#ea580c` | 不變 | 與 risk-high 紅有別 |
| `--lf-severity-medium` | `#0891b2` | `#0284c7` | cyan→sky，歸入藍族、降低「第三種藍綠」的雜色感 |
| `--lf-severity-low` | `#94a3b8` | 不變 | |
| `--lf-info` / `-soft` / `-text` | `#0891b2` / `#e4f6fa` / `#155e75` | `#0284c7` / `#e0f2fe` / `#075985` | 同上歸族 |
| `--lf-warning` 系 | `#d97706` 系 | 不變 | 本就是琥珀，與 accent 自然統一 |
| success／danger／neutral／dark 系 | | 全部不變 | |
| `--lf-success-muted` | — | `#65a30d` | 執行紀錄「已回補」狀態（淺綠，與「當天真的有跑」的 `--lf-success` 分色） |
| `--lf-warning-line`／`--lf-danger-line`／`--lf-success-line` | — | 語意色 30～35% 透明度 | 提示框與「重大」旗標的細環（比實線語意色安靜） |
| `--lf-timeline-mid`／`-low`／`-gap`／`-none` | — | `#fbd5a5`／`#eef0f3`／`#fff1bf`／`transparent` | 主機風險月曆：只有高風險用實色（`--lf-risk-high`）；中風險淡琥珀加底線、無紀錄空框（見 §8.8） |

### 圖表 8 類固定色盤（§8.3 規則 3）

| token | v1 | v2 |
|---|---|---|
| `--lf-cat-storage` | `#4f46e5` | `#1d4ed8`（靛→藍，跟隨主色換族） |
| `--lf-cat-hardware` | `#7c3aed` | 不變 |
| `--lf-cat-security` | `#dc2626` | 不變 |
| `--lf-cat-service` | `#ea580c` | 不變 |
| `--lf-cat-backup` | `#0d9488` | 不變 |
| `--lf-cat-config` | `#64748b` | 不變 |
| `--lf-cat-resource` | `#db2777` | 不變 |
| `--lf-cat-other` | `#94a3b8` | 不變 |

圖表共用 token（`core/charts.js` 以 `cssVar` 讀取，圖表內不寫死 rgba）：

| token | 值 | 用途 |
|---|---|---|
| `--lf-chart-tooltip-bg` | `rgba(27, 42, 65, .92)` | 圖表 tooltip 背景 |
| `--lf-chart-grid` | `rgba(0, 0, 0, .06)` | 長條／折線圖 Y 軸格線 |

熱度與分段色階（報表問題類型熱度表、未結案帳齡；單一色相由淺到深，只有最高一級接近實色，格內一律印數字當非顏色線索）：

| token | 值 |
|---|---|
| `--lf-heat-1` | `#dbe5fb` |
| `--lf-heat-2` | `#b5c9f4` |
| `--lf-heat-3` | `#84a3e8` |
| `--lf-heat-4` | `#3b63c4` |
| `--lf-heat-5` | `#1e40af` |

### Bootstrap 5.3 對接

`--bs-primary(-rgb)`、`--bs-link-*`、按鈕／分頁／dropdown／popover 等元件級變數全部改指向 v2 token；`--bs-primary-rgb` 改 `30, 64, 175`。

## 3. 字型

skill 對 dashboard/analytics 情境的一致首選配對：**Fira Sans（UI/正文）+ Fira Code（資料/等寬）**——「Fira family cohesion. Code for data, Sans for labels.」

- **Fira Sans**（latin，400/500/600/700）：標題與 UI 文字。中文 fallback 維持系統字。
- **Fira Code**（latin，400/600）：新增 `--lf-font-mono`，用於日誌原文、事件 ID、主機名、路徑等技術值——資料密集產品的「精確感」主要來源。
- 交付方式：**self-host woff2**（latin subset，每檔約 20–40KB，共 5 檔 ≈ 200KB 以內）放 `wwwroot/fonts/` + `@font-face`（`font-display: swap`）。**不用 CDN**（§8.1 禁外部請求）、**不引入中文 webfont**（MB 級，違反零依賴精神）。
- token 化：

```css
--lf-font-family: "Fira Sans", "Segoe UI", "Microsoft JhengHei", system-ui, sans-serif;
--lf-font-mono: "Fira Code", "Cascadia Mono", Consolas, monospace;
```

- 數字對齊：統計數值與表格數字欄加 `font-variant-numeric: tabular-nums`（Fira Sans 支援）。
- 字級系統見 §3a。

## 3a. 字級系統

依據：Bootstrap、Tabler 等後台樣板保留瀏覽器預設的根字級；WCAG F94（視窗單位調整的文字無法被縮放與瀏覽器字級設定放大）；
資料密集產品的內文多在 14～16px，按鈕字級等於內文，大小差異用高度與內距表現。背景見 docs/archive/FEEDBACK-72-PLAN.md。

**分層與責任邊界**（下層不得改寫上層）：

| 層 | 內容 | 誰可以改 | 怎麼變化 |
|---|---|---|---|
| 0 使用者 | 瀏覽器預設字級、瀏覽器縮放、作業系統縮放 | 只有使用者 | 站台不覆寫 |
| 1 個人偏好 | 頂列「小／中／大／特大／最大」：`html` 字級＝瀏覽器預設 × `--lf-font-scale`（.875／1／1.125／1.25／1.5）；級距清單只在 `core/font-scale.js`，按鈕與樣式規則要對得上（`FontScaleGuardUiTests`）。版面保證：特大在五個量測寬度、最大在 1600px 以上量測為 0，最大在較窄寬度可能需要橫向捲動 | 使用者 | 不含 vw、vh、clamp、px |
| 2 字階 | `--lf-font-size-*`：xs `max(.75rem, 12px)`／sm .875／base 1／lg 1.125／xl 1.25／2xl 1.5／stat 1.875rem | 設計系統 | 固定，不隨視窗寬度變化；相鄰比值 ≥ 1.11 |
| 3 文字角色 | 角色類別與元件樣式只引用字階（見下表） | 設計系統 | 頁面不寫字級數值 |
| 4 元件尺寸 | 一般按鈕、輸入框、下拉選單＝base；小按鈕、分段控制（`btn-group-sm`）、膠囊＝sm；小按鈕與分段控制的最小高度＝`--lf-control-height-sm`（小尺寸輸入框的高度） | 元件層 | 大小差異用高度與內距表現 |
| 5 密度 | 表格列高與內距 | 元件層 | 不動字級 |
| 6 圖表 | `--lf-chart-text-size`（座標、圖例，指向 xs）、`--lf-chart-tooltip-size`（提示框，指向 sm）；`core/charts.js` 以離屏探針 `.lf-chart-probe__*` 讀實際 px，收到 `lf:font-scale` 時重畫現存圖表 | 圖表封裝層 | 跟著第 1～3 層變化 |

大螢幕：一般頁面不隨視窗寬度放大字，寬螢幕交給作業系統縮放、瀏覽器縮放與版面格線。報表的大螢幕模式另有規則（WEB-SPEC §9.6）：
根字級 `18px × 倍率`、KPI 數字 `64px × 倍率`、結論句 `40px × 倍率`，不受偏好影響；兩個圖表 token 在該模式改指 sm／base。

**文字角色對應**（中檔、瀏覽器預設 16px 時的 px）：

| 角色 | 字階 | px | 套用在 |
|---|---|---|---|
| 頁標題 | 2xl | 24 | `lf-topbar__title`、登入頁標題 |
| 實體標題、結論標題 | xl | 20 | `lf-entity-head__title`、`lf-briefing__headline`、`.fs-4`、`.lead` |
| 卡片標題 | lg | 18 | `lf-card__title`、`modal-title`、`lf-entity-head__title--context`、說明書章內小節（`lf-doc__heading`，不大於所在卡片的章名）、風險日詳情的問題名稱（`lf-issue-cell__title`）、`.fs-5`、`h5` |
| 內文、表格內容、控制項 | base | 16 | `body`、`td`、`.btn`、`.form-control`／`.form-select`（含 `-sm`）、`h6` |
| 標籤、說明、表頭、膠囊、徽章、小按鈕 | sm | 14 | `lf-text-label`、`lf-text-meta`、`.form-label`、`.form-text`、`th`、`lf-chip`、`lf-badge`、`.btn-sm`、分段控制、側欄分組標題、`small` |
| 最小字 | xs | 12 | 圖表座標與圖例、側欄計數徽章、月曆、舊 `.badge`；其他地方不用 |
| KPI 數字 | stat | 30 | `lf-stat__value` |

- 輸入框維持 base，不縮成 sm：iOS Safari 對小於 16px 的輸入框會自動放大整頁。
- Bootstrap 的 `fs-4`／`fs-5`／`h5`／`h6`／`small`／`.lead`／`.badge` 在 `base.css` 一處對到字階；`fs-1`～`fs-3`、`display-*`、`h1`～`h4` 類別的字級含 vw，不使用。
- 守門：`FontScaleGuardUiTests`（根字級、偏好倍率、字階數值與級距、控制項來源、樣式表字級只引用 token、禁用類別）；
  渲染後的字級（角色、字階內、最小 12px、品牌名稱不截斷）由 ui-shots 的探針量測。

## 4. 形狀、陰影、間距、動效

- **圓角**（收緊一階，data-dense 專業感）：`--lf-radius-sm: .25rem`、`--lf-radius: .5rem`、`--lf-radius-lg: .75rem`、pill 不變。
- **陰影**：只給浮在內容上方的東西（下拉選單、popover、modal、toast）。面板靜止時靠 `--lf-panel-ring` 與頁底分開，不靠陰影。只有可點的卡片（連結內的卡、按鈕形式的卡、`lf-card--clickable`）滑過才有回饋：換淺灰底（`--lf-gray-50`）、只給滑鼠裝置、不加陰影不位移；頁首、處理狀態、狀態卡這類不可點的卡片滑過不變（`FrontendConsistencyUiTests` 守門）。下拉選單的陰影直接寫 `box-shadow`（Bootstrap 5.3.8 沒有規則引用 `--bs-dropdown-box-shadow`）。
- **間距**：`--lf-space-*` 不變（已是 4/8 節奏）。表格列高目標 36px、卡片內距 12–16px（skill Data-Dense 建議值，Phase 3 元件層落實）。
- **動效**：每個動態都要有用途——說明東西從哪來、指出哪裡變了、表示系統在忙；純裝飾的不做。**hover／pressed 不得位移佈局**（用底色、色彩）。
  - 節奏只有三種，寫在 `base.css`：快 `--lf-motion-fast` 0.15 秒（滑過、變色、氣泡；`--lf-transition` 是它的別名）、中 `--lf-motion-mid` 0.24 秒（視窗、面板、展開）、離開 `--lf-motion-exit` 0.18 秒；緩動 `--lf-ease-enter`／`--lf-ease-exit`；高度、外距、內距與欄寬這類版面尺寸用 `--lf-ease-move`（起步與收尾都緩，單格移動的距離才平均），淡入淡出仍用前兩條。原生 `<details>` 與 Bootstrap 收合的高度也用 `--lf-ease-move`。循環與定位提示用 `--lf-motion-loop`／`--lf-motion-flash`。樣式表其他地方不寫秒數，`--lf-motion-*` 也只在 `base.css` 定義（`MotionGuardUiTests` 守門）。
  - 版面過程的五條原則，新增的動態都照這個：
    1. **頭尾不跳**：第一格與最後一格，畫面上原有的東西位移不超過 2px。外距、內距、邊框、行距都要算進過程。
    2. **剛按的不動**：剛按的那一顆與主要按鈕留在原位，新內容往下長。例外有兩個：清單尾端的「顯示其餘」跟著內容往下走；視窗內容不到一屏時，頁尾跟著內容平順移動。
    3. **同一處換內容，一次換完**：整塊換掉再淡入，只有外框的高度平順變化。不讓舊的慢慢收、新的慢慢長。
    4. **沒按的不變形**：旁邊的卡片、欄位不拉高、不改寬。
    5. **等資料時不塌**：重查時留著舊內容。內容晚到時先等，最多等 0.3 秒，再展開。
  - 會展開的區塊放在一般的區塊裡，不直接放在有 `gap` 或會換行的 flex、grid 裡（元素一出現就多一段行距，甚至把別的東西擠到下一行）；間距寫在區塊自己身上。
  - 出現與消失：`core/motion.js` 的 `reveal(元素, 顯示與否)`（揭露鈕 `disclosure` 已內建）。`d-none` 在當下就切換，過渡由 `.lf-reveal` 補上，過程中可反向。上下外距、內距與邊框都算進過程；內容遠高於看得到的範圍時，只對看得到的高度（多留 80px）做過程，做完換成完整高度，收合則先瞬間縮到這個高度再開始。勾選項（`.form-check`）與揭露目標是 `flow-root`，浮動的勾選框與子元素的外距不會在過程中穿出去。收起時內容以離開的節奏淡出，佔的位置（高度與間距）進出同一個節奏與曲線。只用在**使用者剛做的動作**讓它出現的內容；由資料決定顯示與否的、輪詢會重畫的維持瞬間切換（`<details>` 同理，焦點在它的 `summary` 上才有過程）。
  - 同一處換一組內容（切模式、切換依賴欄位、切步驟、視窗裡的頁籤）：`core/motion.js` 的 `swap(外框, 換的動作)`。動作裡的 `reveal` 一次到位，新出現的淡入，外框的高度平順變化；舊的不慢慢收。外框是另外加的一般區塊（`class="lf-swap"`），只包會換的那幾個欄位——下面的欄位才跟著平順移動，包太大開頭會跳；不拿 flex、grid、`.row` 當外框（過程要改它的高度，欄位會散開）；例外是 `core/reveal.js` 的 `revealFirstRow`（§6b），它直接拿格線當外框，前提是格線設 `align-content: start`，多出的高度才不會分給各列。視窗裡的頁籤由 `bindTabs` 自動套用（外框是面板的父層），頁面上的頁籤維持瞬間換內容再淡入。內容要另外查、晚到才換上時，換上的那一下再包一次 `swap`。沒有外框可以包的少數地方（兩塊各自 `reveal`），兩塊在標記裡相鄰，收放才互補。減少動態時直接換掉。
  - 表格展開列（`renderTable`）：儲存格不留內距，`.lf-row-detail__fold` 做高度的過程，`.lf-row-detail__body` 放內距與底線。內容要另外查的 `onRowExpand` 回傳 Promise，等它完成才展開、最多等 0.3 秒（超過先展開載入中的樣子，資料到了用高度的過程換上）；箭頭與 `aria-expanded` 在按下時就改，等待中再按一次即取消。程式自己打開的列（重畫後恢復、網址定位、全部展開）傳 `instant`，不等也不過渡。
  - 列印沒有過程：`@media print` 關掉全部動畫與轉場，途中按列印也印得完整。
  - 載入：骨架與轉圈（`renderLoading`／`renderSpinner`）等 `--lf-motion-wait` 0.3 秒才現身，回得快就看不到；經過骨架換上的內容淡入一次，輪詢重畫不動。檢視頁裡等資料的格子留空並掛 `lf-pending`，「載入中…」由樣式表補上，頁面與模組不自行寫這幾個字（`FrontendConsistencyUiTests` 守門）。
  - 重查：第一次載入才出骨架；同一份清單換條件時呼叫端寫 `renderLoading(容器, 列數, { refresh: true })`，舊內容留著、標成忙碌（`inert`、`aria-busy`），0.3 秒後淡化（`.lf-refreshing`），容器內容一換掉就由共用層解除並淡入。會一起變的內容超出容器時以 `busy` 指定停用範圍（報表總覽是整個視角）。換成另一個人、另一台主機的頁面不寫 `refresh`（`RefreshLoadingBehaviorTests` 以檔案清單守門）。解除時焦點落在頁面最上層（原本聚焦的列內按鈕、頁碼已換掉）就放到清單容器、不捲動；焦點還在正要關掉的視窗裡，等視窗關完、開啟者拿回焦點之後仍落在最上層才放到清單。重查途中頁面自己發起的重畫（全選、批次改完、視窗縮放）以 `isRefreshing` 判定：不動清單，只更新選取集合與選取列，新結果到了自然會畫。換上骨架時焦點在容器裡（例如按「重試」），焦點留在清單容器。
  - 忙碌中的按鈕（`withBusy`）維持原寬度，忙碌文字放不下時只留轉圈，文字仍給報讀軟體。還原時只換回它自己放的忙碌內容，等待中被改寫過的按鈕文字保留。
  - 捲到定點用 `scrollToElement`／`scrollToTop`，指出剛定位到或剛被改動的那一塊用 `flash`；頁面不自行寫平滑捲動。
  - 減少動態：全站規則關掉轉場、動畫一格到底，捲動出口改為直接到位，功能與版面不變。轉場不可只縮短：每個樣式變化會多停一格，看起來是閃一下。
- **下拉選項**：`select option／optgroup` 明確指定 `--lf-text` 與 `--lf-card-bg`、`select` 宣告 `color-scheme: light`——選項背景透明時 Windows 版 Chrome 部分寬下拉的選項文字畫不出來（`FrontendConsistencyUiTests` 守門）。
- **焦點指示**：`--lf-focus-ring` 是 2px 面板色間隔＋2px 實心 `--lf-focus-color`（品牌藍），合成後對白底、淡底、頁底都 ≥ 3:1；嵌在列或標頭內的用 `--lf-focus-ring-inset`。半透明光暈對白底只有約 1.5:1，不得使用（`AccessibilityUiTests` 守門）。深色側欄的元件另用淺色外框。
- **捲軸**：顏色由 `html` 的 `scrollbar-color` 繼承到全站（拇指 `--lf-scrollbar-thumb`，軌道透明，對白底 4.8:1）；寬度分兩級——頁面主內容區與 modal 內文維持預設寬度（細捲軸不好抓），側欄選單、`.lf-table-wrap`、`.lf-scroll-*` 這類小型捲動容器用 `thin`。側欄另用 `--lf-scrollbar-thumb-sidebar`（對側欄底 3.2:1），滑過側欄時提亮。只用標準屬性，不用 `::-webkit-scrollbar`。

## 5. Anti-patterns（skill 檢索所得，適用本產品）

- 裝飾性設計（ornate）：不加漸層、玻璃擬態、發光等與資料閱讀競爭的效果。
- 表格無篩選／無排序（No filtering）：既有 §8.6 已保障，不得回退。
- Emoji 當結構性圖示：一律 SVG sprite（既有原則，維持）。
- 寬表格撐破版面：溢出容器一律 `overflow-x: auto`。
- 逐列單獨操作：清單頁維持批次選取（§8.6 #11）。
- 同一種膠囊表示不同種類的資訊：狀態、層級、歸屬一律長得一樣時，有底色的標記就失去訊號（§8.8）。

## 6. 交付前檢查表

可機器判定的項目由 §8.7 的量測工具與守門測試負責，畫面改動交付前必須是 0：
- [ ] 375／768／1280／1920／2560 五個寬度（另 375、1280 的小、大字級）：水平捲軸、元素溢出、點擊區 < 24×24、console 與網路錯誤、卡在載入、情境斷言六項皆 0
- [ ] FHD／2K／4K 首屏（`--matrix screens`）六項皆 0；改到字級時另以 `--font-default 20` 確認尊重瀏覽器字級設定
- [ ] `FontScaleGuardUiTests` 綠：新增的字級只引用 `--lf-font-size-*`，不使用含 vw 的 Bootstrap 字級類別
- [ ] `DesignSystemGuardUiTests`、`AccessibilityUiTests`（文字角色對比 ≥ 4.5:1、焦點可見）綠
人工確認：
- [ ] 1280 與 1920 截圖：畫面上最醒目的是風險訊號，不是按鈕或裝飾；寬螢幕沒有大片無意義空白
- [ ] hover 只變色與陰影、不位移；prefers-reduced-motion 生效；列印樣式存活（佐證層與收合區印出）

- 每個控制項都有可及名稱：說明鈕由 `helpIcon`／`initHelpPopovers` 補「說明：{標題或旁邊的欄位名}」，不逐一標記；輸入欄有可見標籤或 `aria-label`（placeholder 不算）；`renderTable` 列內的按鈕與勾選框名稱自動帶該列名稱，畫面文字不變；動作不是只針對那一列時（例：處理已勾選的全部）標 `data-lf-row-name="off"` 並自己寫好名稱（`ui-global-asserts.json` 每個情境檢查）。
- 版面第一個可聚焦元素是「跳到主要內容」（取得焦點才出現），只移焦點、不改網址；未勾選的核取框／單選框框線用 `--lf-gray-500`（對白底 ≥3:1）。

## 6a. 視窗高度驅動的版面（詳見 docs/archive/FEEDBACK-10-PLAN.md §5）

報表頁是全站第一個「一屏內看完」的版面，作法可供日後同類需求沿用：

- **範圍限定用 `:has()`**：`.lf-layout:has(.lf-report-page)` 才綁 `100dvh`，其他頁維持
  「內容多長就多長」。舊瀏覽器不支援時整組規則失效、頁面回到可捲動——功能不壞，只是不再保證一屏。
- **高度由外而內分配**：頁面 → 圖表區 `flex:1` → 內容列保持自己的高度、圖表列吃掉剩下的高度 → 畫布容器填滿。
  圖表列有下限，放不下時讓頁面往下捲，不把圖壓扁（大螢幕模式沒有人捲動，圖可以縮矮到 130px）。
  每一層都要 `min-height: 0`，否則 flex 子項的預設 `min-height:auto` 會讓內容撐破容器。
- **canvas 絕對定位**：Chart.js 的 canvas 留在文件流裡會回頭撐大容器，形成量測震盪
  （同一視窗尺寸每次載入算出不同高度）。`position:absolute; inset:0` 讓尺寸單向由版面流向圖表。
- **可讀性下限用 px 不用 rem**：那是「圖看不看得懂」的物理尺寸，用 rem 會隨字級偏好與瀏覽器字級設定放大，
  選較大字級反而在同一台螢幕逼出捲軸。
- **Bootstrap `.row` 不直接當 flex 子項**：它的負 `margin-top` 會讓高度算錯，多出幾像素的捲軸；
  外面包一層普通 div 隔開；多欄的卡片列用 CSS grid（`minmax(0, …)`）排列，不借用 `.row`。
- **`overflow: auto` 不是 `hidden`**：視窗矮到觸發下限時內容仍捲得到；hidden 會直接裁掉且救不回來。
- **列印與窄螢幕（≤991px）整組解除**：紙張是分頁的，窄螢幕單欄、自然捲動。解除規則要寫在畫面規則之後（`pages.css` 的報表區）：
  同權重的規則後者勝出，放在載入順序較前的 `layout.css` 會被畫面規則蓋掉。

## 6b. 頁面層級規則（一看就知道要點哪裡）

目標：使用者進任何一頁，三秒內知道「這頁要我做什麼、下一步點哪裡」。以下規則逐條可由 UI 守門測試檢查
（`FrontendConsistencyUiTests` 等），新頁面與改版一律適用。

**動作層級**
- **每頁至多一個主要按鈕**（`btn-primary`，實心）：它就是這頁最常做的那件事。其餘一律 `btn-outline-secondary`（髮絲邊）；
  危險動作 `btn-outline-danger`（無框危險色文字）並經 `confirmAction` 二次確認。modal 內另計（每個 modal 同樣至多一個主要按鈕）。
- **清單列內重複出現的動作**（每列一顆「回覆」）不算頁面主要按鈕，樣式用 `btn-sm btn-outline-primary`（無框品牌色文字）——
  一頁 20 顆實心按鈕等於沒有重點。外觀見 §8.3。無框品牌色文字只放在三種位置：表格列內、分段控制、清單列（`lf-list-row`）；
  頁面、卡片標頭、工具列、選取列與 modal 裡的動作一律 `outline-secondary`，換頁的頁面動作同樣用 `linkButton(…, { variant: 'outline-secondary' })`。
- 主要按鈕的範圍：頁面本體、每個 modal、每個表單、每個清單列（`.list-group-item`，例如初始設定的步驟列）與標了 `data-primary-scope` 的區塊各自至多一顆。
  上面兩條由 `tools/ui-global-asserts.json` 的「按鈕角色」全域斷言在每個量測情境檢查。
- 功能未啟用、前置條件未滿足時，相關動作按鈕**不可呈現為主要樣式**；改顯示指路文字（「到 X 頁啟用」）。

**三種狀態版型必須看得出差別**
- **載入中**：`renderLoading`／spinner，不佔用空狀態版型。
- **空狀態**（`renderEmpty`）：灰色圖示＋標題＋**下一步**（hint 或動作連結）；標題必填、要寫明是什麼資料為空（沒有篩選寫「尚無＿＿」、篩選後寫「沒有符合條件的＿＿」），漏給時主控台出聲；確實「這是正常的」也要明說
  （例：「本期沒有問題訊號——規則、趨勢與關聯層皆未命中」）。下一步不得指向檢視者沒有權限的頁，依能力分流文案。
- **錯誤態**（`renderError`）：警示色圖示＋可讀原因＋「重試」按鈕；**不得借用空狀態版型**
  ——使用者要分得出「壞了」與「沒資料」。

**資訊密度**
- 說明文字的取捨見 WEB-SPEC §8.6a（保留後果句、其餘收進 `?` 或刪除）；一個下拉有多重副作用時，把副作用做成選項旁的對照表，不寫整段散文。
- 日常動線用不到的內容（開發工具、校準、純調校參數）收進「進階」收合區，預設收合、記住使用者的展開選擇（`localStorage`，try/catch 包起來）。
  觸發鈕在卡片標題列內時，`bindRememberedCollapse` 帶 `header` 讓整個標題列可點（與 `<details>` 卡一致）：點空白處或標題文字等同按觸發鈕，標題列上的其他按鈕、連結保有自己的行為，拖曳選字不開合；鍵盤仍操作觸發鈕，標題列不另成焦點停駐點。
- KPI 統計卡一律用 `core/ui.js` 的 `kpiStrip(groups)`（唯一出口，`FrontendConsistencyUiTests` 守門）：卡片分組（可有組標題，列高固定、有無說明圖示同一條基線），組內 grid `repeat(auto-fit, minmax(11rem, 1fr))`（不設上限，4 張卡在 1280 寬同一列；卡片數少於可放的欄數時撐滿整列，詳情頁單組 KPI 的右緣與下方卡片對齊），
  寬螢幕（≥1200px）放得下的組依卡數比例並排、放不下整組換列（兩個 4 卡組要約 1900px 才並排）；575px 以下每列兩張。每張卡固定「數字／標籤／副標」三列，副標沒有內容也保留兩行高，
  同列等高；標籤可換行、副標最多兩行後省略（完整文字在 `title`），可行動的句子放前半。副標只放含資料或口徑的句子。卡片與面板同一語言（透明邊框＋細環）；可點的卡右上角有「›」當靜止時的線索，滑過只變底色，不位移。
- 卡片超過一排且第一排已足夠判斷時，`kpiStrip(groups, { singleRow: true })` 搭配 `core/reveal.js` 的 `revealFirstRow` 只顯示第一排：576px 以上各組同排、卡片撐滿（576～1799px 三組等寬，收合與展開相同；更寬依卡數分寬）；依實際格線欄數收合、一個區域一顆揭露鈕、按鈕寫出被藏的數量與告警數、列印時全部顯示。不用固定高度裁切。揭露鈕放在所屬卡片的標頭列右側（放在格線下方會獨自占一列、孤立在右下角）；沒有卡片可放的指標列放在列下方。

**互動**
- 有視窗開著時通知放左上角（`layout.css`，以 `body:has(.modal.show)` 判斷），不蓋住視窗頁首與頁尾的按鈕；哪個欄位有問題說得出來時寫在欄位下面，不另外跳通知。
- 送出後**就地更新**：只重繪受影響的列或區塊，保留使用者的勾選、展開與捲動位置；不整頁重載。
- 表單驗證錯誤：欄位紅框＋欄位下方 `invalid-feedback` 文字＋`focus` 到第一個錯誤欄位；錯誤訊息容器帶
  `role="alert"` 或 `aria-live`。紅框單獨出現不算完成。
- modal 的送出類按鈕一律在頁尾、與「關閉」同列，順序為「關閉、次要、主要」，內文捲動時仍看得到；
  經 `showDetailModal` 的 `actions` 帶入（預設尺寸），送出表單的按鈕以 `form` 屬性關聯表單，Enter 送出照常。表單要先載入資料的彈窗，按鈕先以停用狀態放進頁尾。
- 結果提示寫在 modal 內文最上方時（驗證、試算、版本衝突、只存成一部分），畫出來就用 `scrollToElement(提示, { block: 'center' })` 捲到看得見：按鈕在頁尾、內文多半已經往下捲，不捲的話按了像是沒有反應。
- 有未送出內容的 modal，Esc／點遮罩／關閉鈕都要先確認；長文字輸入自動保留草稿（見 `core/note-editor.js`）。
  確認由 `core/modal-guard.js` 全站處理（`core/layout.js` 裝一次），頁面不自己接 `hide.bs.modal`：使用者在彈窗內輸入過才問，
  在同一個視窗最下方問「尚未儲存，要放棄嗎？」並把焦點移到「繼續編輯」；程式呼叫 `hide()`（儲存成功）不攔。
  詢問是自己的一列（`.modal-footer.lf-modal-guard`），這段期間頁面的頁尾只由樣式藏起來（`.lf-modal-asking`）、節點不動：視窗可以有好幾個頁尾，頁面在這段期間切換頁尾或按鈕也不受影響。
  按鈕式的選擇也算輸入：切換鈕帶 `aria-pressed`，按一下就改掉欄位內容的快捷鈕（或外層）標 `data-lf-edits`。
  只供檢視的控制項不算輸入：搜尋欄設 `type="search"`，其他篩選與試算條件在欄位或外層標 `data-lf-view`。存檔後視窗不關、內容換成下一步，或整份換成伺服器的最新內容時，呼叫 `clearModalGuard(element)` 重新起算。
  不需要保護的彈窗在 modal 元素設 `data-lf-guard="off"` 並在 `ModalGuardUiTests` 的清單寫明理由；
  `data-lf-guard-note` 在詢問下方加一句補充。
  送出中（`holdOpening` 到 `done()` 之間）關閉不詢問、直接關，結果由通知告訴使用者；回應回來後照舊詢問。
- 視窗的送出（靜態視窗與 `showDetailModal` 開的都是）要認得是哪一次開啟：送出前呼叫 `core/modal-guard.js` `holdOpening(視窗)` 取得 `same`，回應回來後（成功、失敗、斷線）呼叫 `same.done()`。
  要關視窗、把訊息寫進視窗、清掉「改過」之前先問 `same()`；視窗已經關掉或改開別的，就只更新清單與發通知，不改視窗內容、不換頁、不跳確認框。
  回應之後才用到的值（目前這一筆、勾選、開啟時的原值）送出前先存成區域變數。只想記住是哪一次開啟、沒有送出時（驗證、試算、載入）傳 `{ sending: false }`，不影響同一個視窗在途的儲存；
  送出前還要先查詢的也是這樣，每次查詢回來 `same()` 不成立就不送出，並以不自動消失的通知說明沒有送。
  `withBusy` 一律把視窗傳給第三個參數。掃描守門：`ModalGuardUiTests`。
- 視窗裡的送出通知：成功一律寫出是哪一筆；失敗走 `reportSaveFailure(錯誤, same, 名稱)`（請求帶 `silent: true`，沒有填表單、或內容另有草稿保留的動作加 `{ form: false }`）。
  已經不是同一次開啟時，失敗通知寫出是哪一筆而且不自動消失（`toast` 的顯示時間給 0）。
- 每個 `.modal` 都要 `tabindex="-1"`：沒有的話焦點留在背景頁面，Esc 關不掉、Tab 走到視窗後面。關閉後焦點回到打開它的按鈕，由 `core/layout.js` 全站處理；開啟的當下先讓那顆按鈕失焦，淡入期間再按 Enter 不會開出第二個。
  疊在另一個視窗上的視窗（例：確認框）開好之後，焦點不在裡面就放進去一次（同在 `core/layout.js`）：下層的焦點鎖會把焦點拉回下層的關閉鈕，Esc 與 Enter 就打到下層。
  上層關閉後，替最上面還開著的視窗重新掛焦點鎖，焦點回到開啟上層的按鈕（Bootstrap 的焦點鎖全頁只有一組，上層關閉時整組拿掉）。
- `confirmAction` 有三種答案：按確定是 `true`、按取消鈕是 `false`、其他方式關掉（Esc、點遮罩、右上角關閉鈕）是 `null`。
  兩個選項都會做事的詢問（多筆新增遇到已存在的帳號、調回未處理時要不要刪除記憶），兩顆鈕都寫出會做什麼（`confirmText`、`cancelText`），收到 `null` 就整個不做、輸入保留。
- 按下後會消失的按鈕（「覆蓋」「捨棄」「復原」「放棄」），處理完把焦點移到還在的元素；等待中停用按鈕一律用 `withBusy`（等待中也可以關掉的視窗，把視窗元素傳給第三個參數），要接著開視窗就先還原再開。少了這步，焦點掉到頁首，視窗裡按 Esc 沒有反應。
- 網址 hash 對應頁籤（`bindTabs(..., { hash: true })`），深連結必須落在正確頁籤。

**窄螢幕（處理人會在機房用手機看單）**
- 375px 寬必須能完成「看單 → 回覆 → 下一筆」；統計卡、表格工具列在 `< md` 時換列，不固定欄數。
- 處理人會用手機操作的頁面（我的交辦、交辦單詳情、風險日詳情的處理面板）：可點擊元素觸控區至少 36px 高；其餘頁面的下限是 §8.2 的 24×24。清單列的主要動作在窄螢幕不得被擠出畫面（放列尾、允許換行）；窄螢幕隱藏的欄位若帶操作（連結、編輯鈕），摘要行要保留同一個操作。例外：表格可視寬度裝不下 16rem 時（我的交辦在 375 寬、字級「大」以上）動作欄不固定，要往右捲才看得到（§8.4a）。

**處理人畫面的用詞**
- 處理人（只有 `Handle`）看到的概念只有：**交辦單、主機、狀態**。「案件」「日層級狀態」「出現」只出現在管理視角與進階檢視。
  不處理的三種機制在處理人畫面只露出「不處理（需說明）」，靜音與抑制屬管理動作。
- 側欄與頁面標題使用現行導覽定義的顯示字串：`我的交辦`、`排程作業`、`PRTG 維護`、
  `問題負責與靜音`。說明書 manifest 的 `title` 必須對照 `layout.js` 與 View 的實際顯示文字；
  守門測試不能只驗 manifest 內部彼此相等。
- PRTG 的同步／回填啟動入口在「PRTG 維護」；「排程作業」只呈現狀態、進度與停止鈕。
  清理提示要分開說明監看裝置、數值取數對象與歷史資料保留期，不能用一個「範圍外」標籤混在一起。
- 任何外部系統輪詢都要有請求逾時、取消訊號與分頁／批次上限；等待中的畫面必須提供可理解的停止或失敗狀態。

## 7. 落地對應

| 層 | 檔案 | 內容 |
|---|---|---|
| 樣式表 | `wwwroot/css/` 四層，載入順序 `base.css` → `components.css` → `layout.css` → `pages.css`，唯一引用點 `Views/Shared/_Styles.cshtml` | base＝token、字型、元素預設、Bootstrap 元件級變數；components＝跨頁元件；layout＝外殼、頁首、兩欄與側軌、列印與窄螢幕外殼；pages＝單頁專屬 |
| token | `base.css` `:root` 區 | 本文件 §2–4、§8 全部取值 |
| 字型 | `wwwroot/fonts/` + `base.css` `@font-face` | Fira Sans ×4、Fira Code ×1（可變字重 300–700；latin woff2） |
| 元件 | `wwwroot/js/core/ui.js`、`format.js`、`charts.js` + `components.css` | 列高/內距/動效/mono 套用 |
| 頁首 | `ui.js` `renderPageHeader` + `.lf-page-header` | topbar 為唯一標題；頁首只放一句副標與頁面層級動作，每頁至多一個 `btn-primary`（§6b） |
| 處理面板與說明欄 | `handling-panel.js`、`note-editor.js` + `.lf-handling*`／`.lf-note-editor__*`／`.lf-form-actions` | 四區上邊線分隔；chips 自動排欄（最小格寬 4.75rem；右欄 1024 寬約 231px 時兩欄）；說明欄尾區與 textarea 同一外框、`--lf-gray-50` 底；主鈕在獨立動作區 |
| 詳情頁右欄側軌 | `core/side-rail.js` + `.lf-detail-frame`／`.lf-detail-layout`／`.lf-side-rail` | 內容區 ≥ 60.5rem：grid 主欄 `minmax(0,1fr)`＋右欄收合 3rem／展開 `min(20rem, 32%)`；直式按鈕（`writing-mode: vertical-rl`）含標籤與一行摘要；欄寬變化有過程，右欄內容固定成展開寬度（`--lf-side-width`）；放不下兩欄與列印時上下堆疊 |
| 長文字收合 | `ui.js` `collapsibleText` + `.lf-collapsible--clamped` | 超過 300 字才收合；純文字截到分隔符＋「…」，區塊以 9rem 高度＋底部漸層（展開格內漸變到 `--lf-gray-50`）；切換鈕是 `disclosure`（標籤「全文」）、列印全文 |
| 風險日詳情頁首 AI 摘要 | `record-detail.js` `aiSummaryBlock`／`briefBlock` + `.lf-briefing__*`（`components.css`） | 以「AI 摘要」徽章標註，不用 `.lf-ai-block` 的左框淡底；層級由版面表達，不靠框線與徽章。結論列＝AI 標題（`--lf-font-size-xl`、600、`--lf-text`，頁首唯一的大字）＋一顆 `lf-badge--secondary`「AI 摘要」（降級／放棄／分析中／統計模式改放狀態徽章）；其下「重點速報」（`lf-text-label` 眉標列右側複製鈕、`--lf-font-size-lg`／500／行高 1.7、無底無框）與「建議處置」並排，再下一條 1px `--lf-border` 細線分隔「狀況」「趨勢」兩欄；≥ 992px 兩排同為 `repeat(2, minmax(0, 1fr))`，四段排成欄線對齊的 2×2（處置與速報等高），窄螢幕單欄直排，上排缺一則另一佔滿、下排只有一段時在左欄；建議處置是頁首唯一有底色的面（`--lf-primary-soft`、`--lf-radius`、`--lf-space-3`，左側 3px `--lf-primary` 內陰影指示條，眉標 `--lf-primary-text`），統計模式不上底色與指示條；四段共用 `lf-text-label` 眉標（`h3`）；缺值的段連眉標與細線都不渲染；速報、建議處置、狀況、趨勢的文字填滿所在欄、上限 `--lf-measure`，標題不設上限；列印時結論以下單欄、複製鈕不印 |
| 鍵值小表 | `ui.js` `buildKeyValueTable` | 鍵值型小表的共用元件（兩欄 label／value，可選等寬），頁面不自建 `<table>` |
| 版面 | `Views/Shared/_Layout.cshtml` + `layout.css` | 側欄/頂欄新語彙 |
| 版面（排程作業頁） | `Views/Pages/Runs.cshtml` + `.lf-run-*`／`.lf-kv` | 三張等寬狀態卡＋頁籤置頂；進度軌預留高度避免輪詢跳動 |
| 前置 | `wwwroot/lib/bootstrap/dist/` | 5.1→5.3 升級（元件級變數 retheme 的前提） |

## 8. 設計系統 v3：層級、揭露、動作與寬度

色票與 token 見 §2～§5；本節定義「怎麼用」：每頁的層級由版面與共用元件表達，不由各頁拼工具類。
核心原則：**版面能說明的不再寫一遍說明**（同 WEB-SPEC §8.6a）。守門測試在 `DesignSystemGuardUiTests`、`AccessibilityUiTests`。

### 8.1 文字角色

頁面只用角色類別，不再現場組 `small`／`text-muted`／`fw-semibold`；沒有角色的文字就是正文。
一個文字節點只帶一個角色；角色一律用 rem token（Bootstrap 的 `.small` 是相對 em，巢狀會連乘縮小）。

| 角色 | 用途 | 取值 |
|---|---|---|
| `lf-text-title` | 列或區塊的主標 | base、600、`--lf-text` |
| `lf-text-meta` | 次要資訊（次數、時段、來源） | sm、400、`--lf-text-muted` |
| `lf-text-label` | 眉標、欄位標籤 | sm、600、`--lf-text-muted` |
| `lf-text-data` | 技術值與數字 | `--lf-font-mono`、tabular-nums；不在字中斷行（IP、日期、來源名不拆成逐字直排），表格內整段不斷行（欄寬讓給技術值，折行留給成段文字欄；展開列、`lf-break-anywhere` 容器內，以及 `<pre>`／`lf-pre-wrap`／`lf-pre-line` 這類保留換行的內容除外）；放不下的長字串由容器的 `lf-break-anywhere` 斷行 |
| `lf-text-alert` | 風險狀態文字（逾期、失聯、失敗、超限、未回報、資料過期、關聯訊號） | 600、`--lf-danger-text` |

紅、黃、綠字只有三種合法用途：驗證與操作結果走 `statusNote`（`core/elements.js`，失敗 `role="alert"`、其餘 `role="status"`）；
風險狀態走 `lf-text-alert`；其餘一律一般文字色（例：相關帳號是佐證資訊，不是風險訊號，不上紅字）。
變化與持續不是風險狀態：「本期新增」「昨日仍在發生」「↑ N%」「↑ 前期為 0」、未處理台數用一般文字，靠文字與箭頭辨識——每列都紅就分不出輕重。
`lf-text-alert` 的使用處逐檔登錄在 `DesignSystemGuardUiTests`（「紅字只出現在登錄的風險狀態用途」），新增用法先確認是風險狀態再更新登錄。表單必填星號用 `lf-required-mark`（同色、`aria-hidden`）；需要使用者處理才能繼續、或選了會有明顯後果的提示用 `statusNote` 的 warning 型，不降成次要文字。
一行次要資訊用 `metaLine(items)`：空值自動略過，沒有任何有效項目時回傳 null；間隔由 gap 提供，窄寬度整項換行。
行內代碼（`<code>`）是一般文字色加淡灰底（`--lf-neutral-soft`），只在 `base.css` 定一次；指令區塊（`lf-code-block`）用同一個底色，太長時在區塊內左右捲動。
表格裡的帳號、主機名、Sentinel 名稱、來源這類識別值加 `text-nowrap`，不在連字號處斷行；名稱欄給 `lf-minw-md` 讓超長名稱折行不超過四行。

### 8.2 揭露與動作：三種語意三種外觀

| 語意 | 元件 | 外觀 |
|---|---|---|
| 就地展開／收合 | `elements.js` `disclosure(標籤, 目標)` | 箭頭＋文字、無底線、次要文字色，滑過與焦點轉主色；收合朝右、展開朝下；標籤寫所指對象（「全文」「佐證」），展開前後不變，狀態看箭頭與 `aria-expanded` |
| 工具列的次要條件 | `elements.js` `filterDisclosure(目標, 已套用數)` | 同就地展開；標籤「更多條件」後接已套用的條件數（0 個時不寫數字），進頁已有套用中的條件就預設展開 |
| 開 modal 或面板 | `ui.js` `button(文字, { opens: 'dialog' })` | 小髮絲邊按鈕＋圖示（表格列內無框），數量寫進標籤（「原始訊息 3」）；加 `aria-haspopup="dialog"` |
| 換頁 | `a[href]`（走 `appUrl()`） | 主色文字，底線只在滑過與焦點出現 |

`btn-link` 不當按鈕樣式；就地展開的標籤不寫「展開…」。`disclosure` 放在可點擊展開的表格列裡時自行阻止冒泡；列印時按鈕不印、由按鈕管理的目標一律印出（`lf-disclosure-target`），`filterDisclosure` 的篩選欄位除外。
點擊區下限 24×24 CSS px（`max(24px, 1.5rem)`，小字級時 rem 會低於 24px），全站適用；處理人會用手機操作的頁面另依 §6b 至少 36px 高。

### 8.3 按鈕

- **變體白名單**：`primary`（每頁、每個 modal 至多一顆）、`outline-primary`（列內重複動作）、`outline-secondary`（其餘）、
  `outline-danger`（危險動作入口）、`danger`（危險動作的確認鈕）。`confirmAction` 的 `confirmVariant` 只用 `primary` 或 `danger`；
  同一類確認的輕重差別交給確認框內提示框的顏色，不靠按鈕換色。唯一例外：深色側欄上的登出鈕用 `outline-light`。
- **變體名稱是角色，不是外觀**（外觀只在 `base.css` 定義一次）：`primary`／`danger` 實心；`outline-secondary` 面板色底＋髮絲細環（`--lf-border-strong`），滑過出現凹槽底；
  `outline-primary` 無框品牌色文字、`outline-danger` 無框危險色文字，滑過出現對應淡底；表格列內帶圖示的 `outline-secondary` 小按鈕無框，靠圖示辨識。
  `outline-danger` 在表格列、分段控制、清單列以外加危險色髮絲細環（`--lf-danger-line`）——無框文字放在頁面上，靜止時看起來像連結。
  所有按鈕保留 1px 邊框（無框者為透明），強制色彩模式下仍有輪廓。停用：凹槽底、次要文字色、`not-allowed` 游標。
- **分段控制**（互斥或可複選的切換）：全站一種外觀——一條凹槽（`--lf-sunken`），選中的選項浮起成面板色並加粗。`.btn-group` 一律是分段控制；
  不是 `.btn-group` 但子按鈕帶 `aria-pressed` 的容器（設定頁層級）同一外觀。按下狀態以 `.active` 或 `aria-pressed="true"` 表達，新寫的切換兩者都設。
  凹槽裡的停用選項不用一般停用的凹槽底（會與凹槽同色），改為透明底＋淡化。
- **尺寸**：頁首動作、表單動作區、modal footer 用預設尺寸；卡片標頭、工具列、表格列內用 `sm`。
- **位置**：頁面動作在頁首右側；卡片動作在卡片標頭右側；表單動作在尾端靠右、主要動作最右（與 modal 一致）；
  列內動作在列尾；工具列篩選在左、動作在右。
- **篩選列**：「清除條件、套用、更多條件」是一組（`.lf-toolbar__actions`，靠右、整組換行、文字不換行）；「更多條件」放最後，展開的內容緊接在它下面獨立一塊（`.lf-toolbar__form` 包住主列與展開區，同一個表單）。組與組之間只用間距分開，不畫直分隔線（換行後會單獨掉在行首）。篩選標籤限一行、最寬約 20 個字，全名放提示。
- 頁面模組的按鈕一律經 `ui.js` `button()`，不手寫 `btn btn-…` 類別。
- **輸入框加送出**（詢問 AI 的 `.lf-ai__form`）：框畫在外層、輸入框本身無框，「送出」在框內右下，一行時兩者一樣高；取得焦點只亮外框。沒有可送的內容時送出鈕停用（一般停用樣式）。

### 8.4 寬度策略與中斷點

- **中斷點**只用 576／768／992／1200／1600，寫法 `min-width: N`、`max-width: N−0.02`。唯一例外 `max-width: 1799.98px`
  是 KPI 收合時「全部卡片放得下」的內容寬度，不是版面級中斷點。1600 有三處：右欄預設展開（`side-rail.js`）、月曆放大（`.lf-calendar__month`）與我的交辦的期限欄加寬（`.lf-col-due`，後兩處在 `pages.css`）。卡片內頂層表格容器（含 `lf-table-aligned` 裡的）是尺寸容器（`container-type`），展開列內容依它限制在可視寬度內（§8.4a）。
- **元件自己的寬度**（container query，不是版面中斷點）只用兩個值：清單 `lf-list` < 56rem 時選取列的批次動作收進「批次操作」；風險日內容區 `lf-detail` ≥ 60.5rem 才兩欄（清單至少留 640px）。樣式設 `--lf-side-mode: rail`，`side-rail.js` 讀這個變數判斷是不是兩欄，不另寫寬度（`DesignSystemGuardUiTests` 守門）。
- **疊在同一格**（`.lf-stack`）：同一處互換的幾塊（選取列與說明文字、互斥的條件欄位）疊在同一格，看不到的帶 `d-none`、仍佔位置但 Tab 走不到，格高取最高者，切換時下面的東西不動。
- **視窗對齊**：置中樣式的視窗實際靠上（`--lf-modal-top`），內容變高只往下長、按鈕與輸入框不往回跑；一句話的確認框（帶 `lf-modal-confirm`）維持置中。
- `--lf-content-max: 120rem`：單欄頁（設定、初始設定、系統健康）在 View 設 `ViewData["ContentWidth"] = "bounded"`，內容區不超過它、靠左；
  其餘頁面（清單、儀表板、報表、維護頁與詳情頁）隨視窗滿版（`ContentWidthGuardUiTests` 守門）。
- `--lf-measure: 64em`：格線欄或表格欄內成段文字的行寬上限（風險日頁首四段、問題的白話說明與帳號摘要）。這些文字填滿所在欄，欄寬本身已限制行長，上限只防超寬螢幕；在欄內再套更窄的上限會出現「文字只占左邊一截、旁邊整片空白」。窄於 992px 的單欄版面，文字同樣填滿欄寬（平板約 700～900px 行寬）。量測情境「版面-詳情頁滿版-風險日」守住「填滿所在欄或到達上限」。說明書內文（`.lf-doc`）是單欄閱讀頁，另以 46em 限行寬。表格與技術值不套用。
- 寬螢幕（≥ 1600px）詳情頁側軌預設展開，把多出的寬度用在並排，而不是拉長左欄行寬；使用者在本頁按過收合就照使用者的。
- 長字串：`body` 全站 `overflow-wrap: break-word`（沒有空白的連續字串放不下時才斷，一般字詞不受影響）；
  格線欄寬用 `minmax(min(Xrem, 100%), 1fr)`，窄容器不被最小欄寬撐破；資料來的名稱（chip、群組名）比容器寬時換行，不截斷。

#### 8.4a 表格欄寬與鍵值列

瀏覽器預設把多餘寬度均攤到每一欄，寬螢幕上欄與欄之間會空出一大段。表格欄位一律分兩種：
- **短值欄**（日期、數字、狀態、分類、嚴重度）標 `lf-col-nowrap`：不在字中斷行、寬度依內容收緊。
- **吸收欄**：沒有標 `lf-col-nowrap` 的那一欄拿走多餘寬度，通常是名稱或說明；一張表只留一欄（最多兩欄）。一張表有兩個吸收欄時，兩欄都要給比例（`lf-col-share`，各 35%，≥ 992px），否則兩欄怎麼分要看內容，多幾列欄位就左右移。吸收欄放最後一欄時，多出的寬度留在列尾，不會把後面的短值欄推到最右邊。
  資料來的長字串（規則描述、來源名）可能不含空白，吸收欄要加 `lf-break-anywhere`，否則一列就能把整張表撐到上萬 px。
- **固定動作欄**（`stickyLastColumn`）：表格可視寬度裝不下 16rem 的字時不固定在右邊（固定了會蓋掉名稱與編號），改成往右捲才看到，右緣淡出提示照常出現。由 `ui.js` 依實際寬度加上或拿掉 `lf-table-wrap--sticky-action`，所有固定動作欄的表用同一個數字。
- **勾選欄**放最左邊、固定寬（風險日 `.lf-pick-cell`，寬度＝方框加左右內距，`--lf-pick-col`）：旁邊的面板打開、表格變窄時勾選框不移位。沒有勾選權限的人整欄不出現，列印不印。
- **同一張卡片內結構相同的多張表**（群組與授權兩張、風險日詳情各類別）：容器加 `lf-table-aligned`（≥ 992px 改固定版面、最小寬 40rem——側軌展開這類窄容器下表格在容器內捲動，吸收欄不被壓到一百多 px），短值欄用 `lf-col-w-sm／md／lg`（6／10／12rem）給相同寬度，欄位起點才一致；窄螢幕維持自動版面、在容器內捲動。
- 表格內的單行省略說明（`.lf-issue-explanation`，限問題查詢的「問題」欄 `td.lf-issue-col`）寬度 0、至少撐滿儲存格，不參與欄寬計算——否則它的整段文字寬會成為欄的最小寬度，整張表縮不進來。
- 同一列的欄位上緣對齊：欄位標籤旁的說明鈕以上下負邊距抵銷多出的高度（可點範圍仍 24px）；揭露鈕與按鈕、輸入框並排時取 `--lf-control-height-sm`。
- 表格末列不畫底線（分界由卡片邊框提供）。「末列」是看得到的最後一列：選擇器用 `tr:nth-last-child(1 of :not(.d-none))`，`tr:last-child` 會命中收合中的明細列而留下兩條相鄰的線；列印時展開明細列的表格另外補回主列與明細的分界。卡片內容收合、只剩標頭時，標頭同樣不畫底線。
- 表格寬到要橫向捲動時，容器右緣的內容以遮罩淡出（捲到底消失），文字提示只給輔助技術；不用畫在容器上的內陰影——儲存格有不透明底色，會把它整個蓋住。有固定末欄的表格不另加，固定欄左側的陰影就是分界。淡出寬度是 `--lf-table-fade`（2rem）。
- **展開列**（`tr.lf-row-detail`）的縮排、底色與分界寫在 `components.css` 一處，全站可展開的表格共用；頁面放進去的內容不自己加水平內距、底色或外框，左緣才會一致。
  - 左緣對齊主列的文字：縮排是 `--lf-row-indent`＝首欄內距 `--lf-space-3`＋展開箭頭與間隔（`--lf-font-size-base` 的 1.4 倍）。
  - 主列與它的展開區是一組，中間不畫線；展開區下緣畫 2px `--lf-gray-300`，和下一列分開（末列照例不畫）。底色 `--lf-gray-50`，上內距 `--lf-space-3`、下內距 `--lf-space-5`。
  - 內容固定在可視寬度內，右側讓出 `--lf-table-fade`，不落在淡出裡。
  - 展開區的小標比主列的名稱小（名稱 `lf-text-title`，小標 `lf-text-label`）：一樣大時分不出哪個是這一列、哪個是它底下的段落。
  - 列印時主列與展開區之間保留 1px 細線（紙上沒有底色可以分辨），組與組之間同樣是 2px。
- **技術值晶片**（`lf-chip lf-mono`，例如出現日）不在字中斷行，放不下就整顆換到下一列。

**鍵值列**（`.lf-kv`，排程作業狀態卡）：標籤固定 6.5rem、值緊跟其後靠左，長值自然換行並以 `text-wrap: pretty` 避免最後一行只剩一個字；一個值由兩段組成時（時間＋對應數）每段包成 `.lf-kv__part`，換行時整段換。不用兩端對齊——寬螢幕上短值會離標籤好幾百 px。

### 8.5 判斷層與佐證層

資料量大的列（問題、交辦、主機）分兩層：
- **判斷層**（預設可見）：回答「要不要處理」——嚴重度、標題、一句白話、次數與時段、趨勢、狀態，以及入侵判讀必要的帳號／來源摘要。
- **佐證層**（列展開）：回答「憑什麼」——處置參考、登入失敗明細、數值佐證、來源觀測。內容一字不減、列印全顯示，只是換位置。

佐證層的文字分三層，每層只用一種手段區分，不加底色與外框：

| 層 | 內容 | 規格 |
|---|---|---|
| 區標題 | 處置參考、來源觀測等 | `lf-text-label`（sm、600、`--lf-text-muted`），下方 1px `--lf-border` 分隔線；最安靜的眉標 |
| 小標 | 影響、可能原因、處置步驟 | `.lf-guidance__label`：正文色、600、與內文同字級 |
| 內文 | 處置參考的說明與清單 | 一般字級（base）、正文色；處置步驟有先後，用編號清單 |

表格（登入失敗明細）與來源觀測維持 sm 的資料密度；來源觀測的欄位名用 `--lf-text-muted`、值用正文色，時間值用 `lf-text-data`。
各區排在自動分欄的格線（`.lf-evidence`，每欄至少 24rem）：1280 寬、中字級要維持兩欄，下限設成 25rem 就只剩一欄。

判斷層的問題名稱比小標大一級：`lf-text-title` 加 `lf-issue-cell__title`（`--lf-font-size-lg`、600）。同字級同粗細時，分不出哪一行是問題、哪一行是小標。
要調就調這個類別，不改 `lf-text-title` 與 `.lf-guidance__label`，它們在別處也用。

### 8.5a Bootstrap 元件的外觀

鍵盤操作、焦點鎖定、選單定位沿用 Bootstrap；外觀與動態由 `base.css` 覆寫，頁面不另寫。

| 元件 | 外觀 | 動態 |
|---|---|---|
| 彈出視窗 | 深灰遮罩、線條關閉鈕 | 由下往上到位（中）；關閉走「離開」 |
| 下拉選單、主機搜尋結果、說明氣泡 | 面板底加陰影；按鈕的展開箭頭是折線 | 只淡入（快）：位置由定位程式決定，動位移會看到它跳一下 |
| 提示訊息（`ui.js` `toast()`） | 面板底、內文色文字；類型由左側色條與狀態圖示表示 | 淡入上移（中）；離開 0.18 秒 |
| 頁籤 | 選中＝品牌色加底線 | 底線由中間展開 |
| 開關 | 關＝白底灰框灰鈕、開＝品牌色白鈕 | 變色與鈕位移（快） |
| 進度條 | 6px 細軌道、圓頭 | 寬度前進（中） |
| 清單列、頁碼 | 選中加粗，清單列另有左側指示條 | 變色（快） |

進度條的寬度與報讀數值一律由 `ui.js` `setProgress(元素, 百分比)` 一起設；還不知道進度時傳 `null`（滿格、不報數值）。

### 8.6 共用元件一覽（頁面不另寫一份）

| 用途 | 出口 |
|---|---|
| 單一文字節點套角色 | `elements.js` `roleText(角色, 文字)` |
| 「標籤 值」一組（放進 metaLine） | `elements.js` `fact(標籤, 值)` |
| 一行次要資訊 | `elements.js` `metaLine(items)` |
| 容器內的長字串可在任意位置斷行 | `lf-break-anywhere` |
| 表單必填星號 | `lf-required-mark` |
| 就地展開／收合 | `elements.js` `disclosure(標籤, 目標, opts)` |
| 同一處換一組內容（高度平順、新的淡入） | `motion.js` `swap(外框, 換的動作)`，外框是 `class="lf-swap"` 的一般區塊（§4） |
| 常駐說明的文字，沒有內容就收起（收起時留著字） | `motion.js` `setHint(元素, 文字)` |
| 工具列的次要條件（「更多條件 2」） | `elements.js` `filterDisclosure(目標, 已套用數, opts)`，回傳 `{ button, refresh }`；條件由程式帶入（找資料、還原）時用 `refresh({ expand: true })`，收著的條件被改到才看得見 |
| 操作結果與驗證訊息 | `elements.js` `statusNote(error／warning／success／info, 文字)` |
| 按鈕 | `ui.js` `button(文字, { variant, size, icon, title, opens, className, disabled, onClick })` |
| 換頁但要按鈕外觀 | `ui.js` `linkButton(文字, href, opts)` |
| 表格列的次要動作（「更多」下拉） | `row-menu.js` `moreMenu([{ text, title, run, href, opens }])`：列上留主要動作，其餘寫出文字收進選單 |
| 頁內導航（捲到分節、切頁籤） | `lf-nav-item`（句中用 `lf-nav-item--inline`） |
| 整列導向的表格 | `renderTable(..., { rowHref })`：列保有 `<tr>` 語意，第一個沒有互動元素的儲存格放真正的 `<a href>`（`lf-row-link__anchor`，`appUrl` 組網址），以 `::after` 延伸點擊區涵蓋整列；Tab 聚焦、Enter 啟用、中鍵或 Ctrl／Cmd 點擊開新分頁，焦點框畫在整列上。列內其他連結、按鈕、表單控制項與帶 `title` 的元素（進度、關聯訊號格的提示）抬到延伸區之上、保有自己的行為；列內文字無法拖曳選取是延伸點擊區的固有代價；每格都有互動元素時放空連結並以首格文字當 `aria-label`。可展開的列（`rowDetail`／`onRowExpand`）是另一回事，仍是 `aria-expanded` 的列層級切換 |
| 頁籤 | `ui.js` `bindTabs(tabsEl, { onChange(name, 按鈕), hash })`：`ul.nav.nav-tabs` 內 `button.nav-link[data-tab]` 與同層 `[data-panel]` 以 data 值配對（多顆按鈕可共用一個面板）；Bootstrap 5.3 Tab 外掛提供 `tablist／tab／tabpanel` 角色、`aria-selected`、roving tabindex 與方向鍵、Home／End，`bindTabs` 補 id、`aria-controls`、面板 `d-none`、面板 `aria-labelledby` 與 hash 同步（`history.replaceState`、不捲動；進站與 `hashchange` 依 hash 切換，hash 進選擇器前經 `selectors.js`）。非作用中面板初始 HTML 自帶 `d-none`。頁面以程式切頁籤用 `showTab(頁籤列 id, 名稱)` 或 `bindTabs` 回傳的 `show(名稱)`，不對頁籤按鈕模擬點擊 |
| 請求序號（舊回應不得蓋掉新結果） | `async-guards.js` `createSeqGuard()`：`next()` 取序號、`isCurrent(序號)` 判斷；頁面不手寫遞增計數器（`SharedExitGuardUiTests` 守門） |
| 只有圖示的連結 | `lf-icon-link` |
| 詳情頁頁首卡 | `lf-entity-head`（`__title`／`__link`／`__badges`／`__actions`／`__facts`，layout.css） |
| 可展開表格就地重繪保留展開 | `renderTable(..., { rowKey, expandedKeys })`；`toggleAllTableDetails` 走列自己的切換 |
| 表格欄寬（短值欄、同卡多表對齊） | `lf-col-nowrap`、`lf-col-w-sm／md／lg`、容器 `lf-table-aligned`（§8.4a） |
| 詳情頁側軌按鈕摘要 | `side-rail.js` `setSummary(key, 短摘要, 完整文字)`：直式按鈕高度上限 16rem（放得下「逾期・處理中 結案 15/20」），完整文字放提示 |
| KPI 數字語意色 | `kpiStrip` 的 `variant` → `lf-stat__value--danger／warning／secondary`：只有 `danger` 上色；`warning` 數字維持文字色、標籤前一顆警示色圓點；`secondary`（零或無事）淡化 |
| 狀態、層級、旗標標記 | `format.js` `statusBadge`／`severityBadge`／`riskBadge`／`elevatesBadge`（形式見 §8.8） |
| 複製文字到剪貼簿 | `clipboard.js` `copyText(文字)` → `{ ok, method }`／`{ ok: false, reason }`：優先 `navigator.clipboard`，http 等非安全來源退回隱藏 textarea＋`execCommand('copy')`；失敗時把 `reason` 顯示給使用者，頁面不直接呼叫 `navigator.clipboard` |
| 欄位錯誤（紅框＋訊息，含 `aria-invalid`、`aria-describedby`、訊息 id） | `field-errors.js` `setFieldError(欄位, 文字, { feedback })`／`clearFieldError(欄位)`；頁面不手寫 `is-invalid`（`bindPastDateCheck`、`confirmActionWithReason` 也走它） |
| 系統推得出的值帶進空欄位（標「系統帶入，可修改」，按儲存才生效；不蓋已存值與使用者改過的值） | `form-assist.js` `prefill(欄位, 值)`／`clearPrefill(欄位)`；站台網址 `siteUrlSuggestion()`、AD 基準 DN `adBaseDn(伺服器欄)` |
| 讀數字欄位（空欄位不當成 0） | `number-field.js` `readNumberField(欄位或 id, { required, integer, message })` 空值回 `null`、必填時標欄位錯誤；一組欄位用 `readNumberFields({ 鍵: 欄位 })` 回 `{ ok, values }`；填 0 回 0 |
| 網址 hash 或資料字串進 CSS 選擇器 | `selectors.js` `currentHashId()`、`findByData(名稱, 值, root)`、`escapeSelectorValue(值)`：值經跳脫、找不到回 `null`、不擲例外 |
| 文字排序 | `collation.js` `compareText(a, b)`（`Intl.Collator('zh-Hant', { numeric: true })`：中文依語系、"9" 排在 "10" 前）；`sortRows` 的字串欄位已使用 |
| 狀態輪詢 | `async-guards.js` `pollWhile(fn, 間隔或 (ctx) => 間隔, { pauseWhenHidden, backoffMaxMs })`：間隔可依上一輪結果（`ctx.lastResult`、`ctx.failures`）重算；`pauseWhenHidden` 在背景分頁暫停、回前景立即補一次；`backoffMaxMs` 讓連續失敗時退避。導覽列的徽章、執行中告示、排程狀態、已耗時計時與精靈掃描進度都走它；頁面不手寫遞迴 `setTimeout` 或 `setInterval` 輪詢 |
| 二次確認 | `ui.js` `confirmAction({ title, message, confirmText, cancelText, confirmVariant })` 回 `true`／`false`／`null`（確定／取消鈕／其他方式關掉），用法見 §6b |
| 視窗送出中改開別的、送出失敗的通知 | `modal-guard.js` `holdOpening(視窗)` 回傳 `same()`／`same.done()`；`reportSaveFailure(錯誤, same, 名稱, { form })`，用法見 §6b |
| 編輯視窗的版本衝突（別人剛改過） | `conflict-notice.js` `conflictNotice(重新載入)` 回傳要放進視窗的節點：警示、說明與「重新載入」鈕，使用者、規則、主機三個編輯視窗共用 |
| 建立抑制 | `suppression-post.js` `submitSuppression(網址, 本文)`：同一目標與範圍已有未到期的一筆時回 `{ old, list }`、什麼都不改，否則回 `null`。本身不是視窗的入口用 `createSuppressionAsking`，它會用確認框問要不要取代 |
| 對話框（詳情與表單） | `ui.js` `showDetailModal({ title, body, size, fullscreen, onClose, actions })` 回傳 `{ close(), element }`；會送出的彈窗把按鈕節點放進 `actions`（見 §6b），頁面以 `close()` 關閉，不模擬點擊 `data-bs-dismiss` 按鈕；送出處理在建立對話框之前就要定義時，先宣告 `let modal = null`，建立後指派、處理中呼叫 `modal?.close()` |
| 清單頁勾選（跨頁保留、表頭全選、選取列） | `ui.js` `createPageSelection({ keyOf, isSelectable, getPageItems, labels, bar, onSelectAll, onChange })`：`onChange` 在勾選集合有變（逐列、全選、清除）時通知頁面同步按鈕狀態，選用。`bar.idleId` 是和選取列疊在同一格的說明或空白：沒勾選時顯示它，勾選不推動清單；窄清單的批次動作用帶 `data-batch-for` 的選單項代按原按鈕 |
| KPI 卡就地套用條件（不換頁） | `kpiStrip` 卡片的 `onClick`：一般點擊攔下改走它，同時保留 `url` 讓中鍵與新分頁可用 |
| 「清單有更新」提示（我的交辦、交辦單頁） | `list-update-notice.js` `createListUpdateNotice({ anchor, onReload })` 回傳 `{ rebase }`：訂閱 `lf:badges`、不另開輪詢；頁面自己重載清單後呼叫 `rebase()` |
| 網址參數只認限定值（排序、狀態下拉） | `paths.js` `urlParamChoice(search, 名稱, 合法值清單)`：不在清單內回 `null`，沿用頁面預設 |
| 交辦單的台數口徑文字 | `format.js` `hostCountText(列)` 回「進行中 N 台」，累計台數或件數和它不同時接「；累計 M 台、K 件」（台＝不重複主機數、件＝成員數） |
| 交辦單清單的嚴重度欄與標記（新、復發、退回、觀察到期） | `format.js` `workOrderSeverityCell(列)`、`workOrderFlagBadges(列, { recurrence })`：我的交辦與交辦總覽共用 |
| 今天起第 N 天的日期（快捷「3／7／14 日」、觀察天數換算） | `format.js` `dateAfterDays(天數)`，回本地日期字串 |
| 「不再顯示這個問題：選哪一種」比較表的文字 | `hide-guide.js` `HIDE_GUIDE_COLUMNS`／`HIDE_GUIDE_ROWS`／`HIDE_GUIDE_LEAD`：純資料，問題查詢與說明書 19 章共用同一份說法，頁面不另寫一份 |
| 「不再顯示這個問題…」三問句對照 | `hide-triage.js` `TRIAGE_TABLE`（多久×範圍×已交辦的單共 18 格，每格對應既有端點或附不提供的原因）、`triageAvailability`、`buildTriagePlan`：純資料與純函式，套用面板 `pages/hide-triage-panel.js` 只負責畫面與送出 |
| 不顯示設定總覽的儲存格文字 | `hide-summary.js` `muteText`／`conclusionText`／`suppressionText`／`dismissedText`：沒有該設定回 `null`，畫面寫「—」 |
| 頁頂主機快速搜尋（名稱或 IP，最多 10 筆） | `host-quick-search.js` `initHostQuickSearch(user)`（`layout.js` 掛在頂列）：走 `GET api/hosts?query=&limit=`、請求序號守門、結果浮層 `lf-host-search__results`，連結走 `hostSearchHref`（`appUrl`） |
| 使用者編輯視窗的群組即時摘要 | `user-group-summary.js` `createUserGroupSummary({ host, fetchPreview })`、`summaryLines(預覽)`：能力、可見主機、是否在派工池，連點勾選以請求序號守門 |
| 規則維護直接開某條規則的編輯 | `paths.js` `ruleEditUrl(規則 Id)` 回 app 內路徑（呼叫端再套 `appUrl`）；交辦單頁與問題查詢的「調整這條規則」共用 |
| 圖表工具列的完整 CSV 下載 | `charts.js` `attachToolbar(container, { …, csvHref })`：有給才多一顆「下載 CSV」連結，整份資料由伺服器串流，不是畫面上的列 |
| 含不定長文字、需換行的標記 | `lf-badge--wrap`（`components.css`）：可換行、不超出儲存格，例：風險日詳情處理狀態欄的案件徽章 |

表格內的勾選框（含可展開列第一欄）、換頁連結（滑過才有底線）、分頁鈕、排序表頭、關閉鈕、說明圖示鈕、`summary` 的點擊區都已在共用樣式處理。
表格寬到要橫向捲動時，卡片內頂層表格的展開列內容固定在可視寬度內、不落在右緣淡出裡（尺寸容器＋sticky，§8.4a）。

### 8.8 標記與顏色訊號

有底色的標記是稀有資源：一張表格裡每列都有兩三顆彩色膠囊時，就沒有東西被看見。

- **一般標記＝圓點加文字**（`lf-badge lf-badge--<變體>`）：無底無框，前方一顆圓點，文字維持文字色。變體只決定圓點顏色
  （`danger`／`warning`／`success`／`info`／`primary` 為語意色，`neutral`／`secondary`／`light`／`dark` 為灰）；同一個變體可以表示狀態，也可以表示標註。
  圓點以邊框畫（列印不印背景色時仍在）；帶圖示的標記不畫圓點，由圖示表示。相鄰的標記間距大於圓點到文字的距離（沒有底色當邊界，靠間距分組）。
- **層級**（嚴重度、日風險等級）由層級出口加 `lf-badge--level`：`severityBadge`、`severityCountBadge`、`riskBadge`。只有最高一級（風險「高」）保留淡底。
- **「重大」旗標**由 `elevatesBadge` 加 `lf-badge--flag`，保留淡底——這兩個是全站僅有的有底色標記。
- **標籤外觀的例外**：內含移除鈕的條件標籤（`:has(> button)`，例：問題查詢已選主機）與明確加 `border` 的歸屬標籤（群組、負責人），維持細框標籤、無圓點。
- **KPI 數字**：見 §8.6；最嚴重的類別卡（`lf-card--critical`，`dashboard.js` 以這個類別判斷告警）不加色條，數字轉危險色。
- **報表總覽**：紅橘只出現在走勢的高、中兩條線、結論句的逾期字樣與資料提醒的圓點；清單列不加嚴重度標記。
- **主機風險月曆**：只有高風險用實色；中風險淡琥珀加 3px 底線（灰階下與低風險分得出）、低風險近中性、無紀錄空框。圖例的色塊用同一組 token 與線索（`data-legend`）。
- 不使用 Bootstrap 的實心徽章（`badge bg-*`、`text-bg-<語意色>`、以對照表欄位組出的 `bg-*`）：頁面建立的標記一律走 `statusBadge`，頁面固定元素（有 id、由程式換狀態）直接寫 `lf-badge lf-badge--<變體>` 類別；`DesignSystemGuardUiTests` 掃 `wwwroot/js` 與 `Views` 守門。計數不是狀態，寫成純數字（`lf-text-data`），只在需要處理時才加標記。

### 8.7 驗收工具（LogForesight.Tests）

- **資料集** `UiFixture/`：經產品 `StorageBackend` 產生涵蓋版面邊界的 SQLite（長名稱、無空白長字串、HTML 字元、0／1／極多筆、各種狀態與角色）。
  一般測試每次斷言矩陣齊全；設 `LF_UI_FIXTURE=<目錄>` 時把 DB 與情境清單留在 `<目錄>/ai`、`<目錄>/noai`。
  資料日期相對於產生當天（「昨日」就是產生前一天），隔天截圖前要重產，否則預設期間是空的。
  另設 `LF_UI_FIXTURE_VOLUME=<主機數>` 會在邊界資料之上疊加量體（N 台主機 × 28 天、十個主機群組、經交辦協調器建立的交辦單），供資料量下的操作實測；未設時不執行。
- **啟動站台** `tools/ui-serve.mjs --fixture <目錄>/ai [--port] [--path-base /LogForesight]`：從獨立發佈目錄、以資料集複本啟動（不鎖 bin、背景服務改寫不影響下一次）。
  Git Bash 會把 `/LogForesight` 改寫成 Windows 路徑，要加 `MSYS_NO_PATHCONV=1`。
  站台或量測執行中不要同時跑 `dotnet test`：機器忙時 Node 行為案例會逾時（輸出空白而失敗），單獨重跑就過。
  `ui-shots.mjs` 被逾時或中斷時會留下無頭 Edge 程序，累積後同樣讓行為案例在約 5 秒處逾時：跑測試前清掉命令列含 `--headless` 的 `msedge`（不要動使用者自己開的瀏覽器）。
  情境步驟 `evalAssert`（函式本體，回傳 null 通過、字串為失敗訊息）用來量六項指標以外的東西：圖示外框是否落在按鈕內、字高下限、欄數、是否需捲動。
  `hover`（選擇器或 null）以真實滑鼠事件移入，量滑過樣式；`key`（Enter、Escape、方向鍵、Tab、空白）對目前焦點送真實按鍵，量鍵盤操作；`type`（選擇器、文字）與 `select`（選擇器、值或顯示文字）填表，送出用 `click`，找不到元素或選項一律失敗；`tools/ui-global-asserts.json` 是每個情境都跑的全域斷言（載入後與步驟後各一次，失敗計入 assert 項），`--global`／`--no-global` 切換。
  其中兩條守頁面高度：「文件不高過版面外框」（比 `.lf-layout` 高超過 1px 就紅，並指出最低的元素）與「絕對定位元素留在自己的捲動容器裡」。
  `visually-hidden` 這類絕對定位的元素放進沒有定位的捲動容器，會照內容的位置把整份文件撐高，頁面下方多出一片空白；捲動容器要有定位（例：`.lf-table-wrap` 是 `position: relative`）。
  `click` 是程式觸發，不移動焦點也不算「使用者操作過」；要量焦點歸還，先送一次 `key` 再聚焦。`type` 與在 `evalAssert` 裡填值也不算使用者輸入；要量關閉前的詢問（§6b），先聚焦欄位、再以 `key` 送一個空白。工具固定模擬「頁面有焦點」（`Emulation.setFocusEmulationEnabled`）：無頭瀏覽器的焦點狀態不固定，`focusin` 不觸發時焦點類情境會時好時壞。量動態的情境標 `"motion": true`（不模擬減少動態、先當作操作過頁面），量進頁當下另加 `"untouched": true`；`media` 步驟切成列印樣式。
  量展開、收合與換內容用 `steady` 步驟（`click` 或 `select`，加 `keep` 列出不能動的元素）：把過程停在幾個時間點逐一比對畫面上原有的元素，開頭、途中、結尾跳動、橫移、內容晚到再推一次、剛按的那一顆移動都算失敗，畫面沒有任何變化也算失敗。用它的情境要標 `"motion": true`。
  修畫面缺陷時先寫會紅的斷言、在未修正的建置上確認它紅，再修——六項量測抓不到「欄位起點不一致」「孤立元素」這類版面關係。
- **截圖與量測** `tools/ui-shots.mjs --base <網址> --fixture <目錄>/ai [--matrix full|widths|quick|screens] [--height] [--only]`：
  溢出量測（`overflow`）除了比元素方框，也抓「方框在格子內、文字越過格子」——格線欄 `minmax(0, 1fr)` 內不斷行的長值屬於這一型。
  情境清單 `tools/ui-scenarios.json`（資料集網址寫 `fixture:<鍵>`），步驟見檔頭；輸出截圖與 `summary.json`，任一量測項非零時結束代碼非零。
- **前後比對** `tools/ui-diff.mjs <基準> <新輸出>`：位元組相同或列出像素差異範圍。
