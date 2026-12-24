# 問題負責與靜音（AI 參考指引）

## 不顯示設定總覽（N、F16-4）

頁面分兩個分頁：「問題負責」（`#owners`，預設）與「不顯示設定」（`#hidden`，打開時才載入）。後者的總覽表每個問題一列，資料來自 `GET /api/admin/issue-owners/hide-summary`（需 `Maintain`，`IssueHideSummaryService`），四個來源各一次批次查詢：問題檔案（靜音迄日、機房結論）、抑制清單、規則表、被「不再自動派工」擋住的案件。判定重用既有函式：靜音 `IssueProfile.CurrentMute`、不再打擾 `DispatchContext.DismissedCases`（台數與待派頁清單每組相同，其中「會恢復」依 `DismissalRelease.RemainingDays`）、抑制取尚未到期的規則型與簽章型。

- 規則型抑制要反查有哪些問題，只看近 30 天出現過的問題（多一次聚合查詢，且只在有生效中的規則型抑制時才查）；近期沒出現、也沒有其他三種設定的規則抑制不在總覽，完整清單在規則維護「告警抑制」。
- 一列四欄各自可為空；四者皆空的問題不列。每欄旁的動作：靜音與結論「解除」（既有的 DELETE 端點）、抑制「前往規則維護」、不再打擾「前往待派頁」。

## 頁面基本資訊與存取架構

- **頁面路徑**：`/admin/issue-owners`。
- **存取權限**：需要 `Maintain` 能力（`Capability.Maintain`，admin 角色或具備 Maintain 權限者可存取）。
- **後端端點**：
  - 列表查詢：`GET /api/admin/issue-owners`，對應服務為 `IssueOwnerAdminService.List`。
  - 近期問題候選清單：`GET /api/admin/issue-owners/recent-issues`，對應服務為 `IssueOwnerAdminService.RecentIssues`。
  - 儲存負責人規則：`PUT /api/admin/issue-owners`，對應服務為 `IssueOwnerAdminService.Upsert`。新增時帶 `isNew: true`，清單上已有這一筆就拒絕；省略時直接覆寫。
  - 設定機房結論：`PUT /api/admin/issue-owners/{source}/{eventId}/conclusion`，對應服務為 `IssueOwnerAdminService.SetConclusion`。
  - 解除機房結論：`DELETE /api/admin/issue-owners/{source}/{eventId}/conclusion`，對應服務為 `IssueOwnerAdminService.ClearConclusion`。
  - 刪除規則：`DELETE /api/admin/issue-owners/{source}/{eventId}`，對應服務為 `IssueOwnerAdminService.Delete`。

## 資料模型與識別鍵設計

- **實體模型**：`IssueProfile`（由 `IIssueOwnerStore` 持久化儲存）。
- **唯一複合鍵**：`(SourceName, EventId)`。
  - **Windows 問題**：`SourceName` ＋ 正整數 `EventId`。顯示格式為 `{SourceName} ({EventId})`，例如 `disk (7)`、`DCOM (10016)`。
  - **Linux 問題**：`EventId` 恆為 `0`。顯示格式由 `FormatDisplayLabel` 格式化為純來源名稱 `{SourceName}`，絕不顯示無意義的 `(0)`。
- **儲存欄位**：
  - `SourceName`（字串，必填，忽略大小寫）。
  - `EventId`（整數，≥ 0）。
  - `OwnerUserIds`（使用者 ID 列表，`List<long>`）。
  - `Note`（備註字串，選填）。
  - `ConclusionStatus`（字串，`resolved` / `wont_fix` / `false_positive` / `known_noise` 或 null）。
  - `ConclusionNote`（字串，設定結論時必填）。
  - `ConcludedById` / `ConcludedByAccount` / `ConcludedAt`（紀錄下結論之人員與時間）。
  - `AutoApply`（布林值，是否在未來夜間分析中自動套用此結論）。
  - `UpdatedAt` / `UpdatedByAccount`（最後修改人員與時間）。

## 控制項與使用者介面細節

### 1. 清單視圖（`#issue-owner-list`）
- **標題工具列**：
  - 頁面標題「問題負責與靜音」。
  - Popover 說明按鈕：說明問題負責人與機房結論的跨主機長期效力。
  - 「新增規則」按鈕（`#issue-owner-new`）：點選呼叫 `openModal(null)` 開啟彈窗。
- **表格欄位**：
  1. `問題`：由 `issueLabel` 渲染問題標籤（Windows 顯示 `Source (EventId)`，Linux 顯示 `Source`）。
  2. `負責人`：列出 `ownerNames`（`顯示名稱(帳號)`，以頓號「、」分隔），若未指派顯示「（無）」。
  3. `近期出現（30 天）`（`text-end`）：顯示 `recentHostCount` 台主機，最近 `recentLastSeen`（YYYY-MM-DD）；若過去 30 天內未出現則顯示「尚未出現」。
  4. `備註`：顯示 `note` 內容。
  5. `機房結論`：
     - 若無結論顯示淡色「（無）」。
     - 若有結論顯示結論狀態文字 `conclusionStatusText` ＋（若 `autoApply` 為 true 顯示「（自動套用中）」）＋ 下方小字 `conclusionNote` ＋ 下方小字 `由 {concludedByDisplayName}({concludedByAccount}) 於 {concludedAt} 設定`。
  6. `靜音`：沒有靜音時顯示「靜音」鈕；靜音中顯示「靜音至 日期」與「延長」、「解除」。靜音與機房結論都只出現在已有問題設定的列；問題沒列在這頁時，要先「新增規則」，或從問題查詢「依問題」那一列直接靜音。選「代為結案為『不處理』」需同時具指派與處理權限（畫面提示「代為結案需要指派與處理權限」）。
  7. `更新`：顯示 `updatedAt` 日期時間與更新者帳號/名稱。
  8. `操作`（`stickyLastColumn`）：
     - 編輯按鈕（`pencil` 圖示）：開啟編輯彈窗。
     - 刪除按鈕（`trash` 圖示，`outline-danger`）：跳出確認對話框進行刪除。

### 2. 新增／編輯彈窗（`#issue-owner-modal`）
- **視窗標題（`#issue-owner-modal-title`）**：新增時為「新增問題設定」，編輯時為「編輯問題設定」。
- **問題選擇區塊（`#issue-owner-picker-field`）**：
  - 下拉選單 `#issue-owner-picker`：資料來源為 `/api/admin/issue-owners/recent-issues`（近 30 天內出現過的問題，依受影響主機數降冪排序）。選項格式為 `{label} — {hostCount} 台主機`，清單上已有這一筆時後綴 `（已有設定）`。
  - 選到或手動輸入到已有設定的問題時，顯示「這個問題已有設定。」與「開啟現有設定」，「儲存」停用（`#issue-owner-existing`）。只有機房結論或靜音、沒有負責人的也算已有設定。
  - 已打了備註或勾了負責人時，按「開啟現有設定」會先就地確認「剛輸入的內容不會保留。」，選「仍要開啟」才換成現有設定，選「取消」就留在原處。
  - 切換按鈕 `#issue-owner-manual-toggle`（一般次要按鈕）：「找不到？改為手動輸入」，點選後隱藏選擇器並展開手動輸入欄位。
- **手動輸入區塊（`#issue-owner-manual-field`）**：
  - `#issue-owner-source`：來源（Source）文字輸入框，如 `disk`、`DCOM`。必填。
  - `#issue-owner-event-id`：Event ID 數字輸入框（`<input type="number" min="0">`）。必填。
- **編輯模式下的鎖定機制**：
  - 當編輯既有規則時，`#issue-owner-source`、`#issue-owner-event-id` 與 `#issue-owner-picker` 均設為 `disabled = true`，且切換手動按鈕被隱藏。此設計旨在防止編輯時誤改鍵值導致搬移規則與歷史對應錯亂。若欲變更問題鍵值，必須刪除後重新建立。
- **已選擇摘要（`#issue-owner-selected-summary`）**：
  - 即時監聽輸入與下拉變更，顯示「已選擇：{displayLabel}」，提供視覺回饋避免使用者儲存前混淆。手動輸入近期清單沒有的問題時不顯示這一行。
- **負責人選單（`#issue-owner-users`）**：
  - 多選核取方塊列表，列出所有狀態為啟用（`active: true`）的使用者。編輯時另列原本就掛著的停用者，標「（已停用）」、預設勾選；不動就保留，取消勾選才移除。
  - 停用的人不能新加進來，後端會回「指定的使用者已停用：帳號。」。
  - 支援文字過濾搜尋。
- **備註輸入框（`#issue-owner-note`）**：
  - `<textarea rows="2">`，選填。
- **機房結論區塊（`#issue-owner-conclusion-section`）**：
  - **顯示時機**：僅在編輯既有規則（`rule != null`）時顯示；新增規則時此區塊強制隱藏（`d-none`），因為負責人與機房結論為兩支獨立 API，必須先有持久化的 `(Source, EventId)` 記錄方能設定結論。
  - 目前結論提示（`#issue-owner-conclusion-current`）：顯示當前已設定的結論狀態、原因與是否自動套用。
  - 解除結論按鈕（`#issue-owner-conclusion-clear`，危險色文字按鈕）：若已有結論時顯示。點選彈出確認對話框，確認後呼叫 `DELETE .../conclusion` 解除結論。
  - 結論狀態選單（`#issue-owner-conclusion-status`）：
    - `""`（留空）：表示本次儲存不變更機房結論（既有結論維持原樣）。
    - `resolved`：已處理。
    - `wont_fix`：不處理。
    - `false_positive`：誤報。
    - `known_noise`：已知雜訊。
  - 結論詳細欄位（`#issue-owner-conclusion-fields`）：當 status 有選取非空值時展開。
    - `#issue-owner-conclusion-note`：原因文字方塊（必填，若為空送出時會提示「請填寫機房結論的原因」）。
    - `#issue-owner-conclusion-auto-apply`：核取方塊「之後新出現的主機日也自動套用這個結論」。
- **儲存送出邏輯（`form.submit`）**：
  1. 驗證 Source 與 Event ID 是否合法。
  2. 若有選取結論狀態，驗證結論原因是否已填寫。
  3. 呼叫 `PUT /api/admin/issue-owners` 更新負責人名單與備註。
  4. 若有設定機房結論，接續呼叫 `PUT /api/admin/issue-owners/{source}/{eventId}/conclusion` 更新結論。
  5. 顯示 Toast「已儲存問題設定」，關閉彈窗並重新載入列表。

## 系統業務運作與聯鎖機制

1. **夜間批次分析自動交辦**：
   - 當夜間批次分析於某主機某日產出問題、這台主機還沒有人處理且沒有續掛單接手時，若該問題命中 `IssueProfile` 且設有 `OwnerUserIds`，系統把這台主機掛進負責人此問題的進行中交辦單，沒有就建一張來源為「負責人規則」的交辦單（進該員「我的交辦」頁）。
   - 多位負責人時交給手上進行中件數最少的人；停用、沒有處理能力、暫停接單的負責人不選，全部不可用時交給自動派工。
   - 派工閘門同樣適用：問題靜音中、命中告警抑制、該主機標過已知雜訊、嚴重度不在未處理計算等級、上次以不處理類結案（不再打擾）時都不派。
2. **警報郵件路由優先權**：
   - 在「系統管理 > 設定」的「郵件通知」頁籤勾選「同時通知負責人」時，系統會逐主機日檢查問題清單。負責人是另外加寄（全域收件人照收）；若命中問題負責人規則，加寄對象是問題負責人而不是主機負責人；若問題負責人有多位，則一併通知所有問題負責人。
3. **授權穿透與可見範圍**：
   - 使用者一旦被指派為問題負責人，系統在計算其可見主機時（`IVisibilityService`），會自動納入在資料保留天數（`RetentionDays`）內曾出現該問題的所有主機。
   - 該使用者同時自動獲得 `Handle`（處理狀態維護）與 `ConfirmPermission`（權限異動確認）能力。
4. **機房結論自動套用（`AutoApply`）**：
   - 若問題設定了機房結論並開啟 `AutoApply`，夜間分析於新主機日產出該問題時，會自動將該問題的狀態標記為指定結論（如 `known_noise`），並填入設定的原因與標註系統自動套用。
   - 該問題在報表與儀表板的重點排行計算中，若所有受影響主機均已有結論，會被自動排除出重點排行版面，減少背景雜訊干擾。
5. **問題靜音**：
   - 靜音區間存在問題設定中（`Mutes`：起日、迄日、原因、設定者），`PUT/DELETE /api/admin/issue-owners/{source}/{eventId}/mute`，需 `Maintain`。
   - 時長 1～365 天；今天已在靜音中再設定（「延長」）＝重設迄日，選的迄日比目前早時視窗會加註「比目前的靜音短」；解除＝迄日改成昨天。
   - 對進行中交辦單的處置：「暫停，到期自動恢復」（處理人收「靜音暫停」；提前解除靜音時收「靜音恢復」，兩者都需「交辦單通知」開啟；未開啟時，代為結案的附註會提示自行告知處理人（選「暫停」本身沒有提示）；提前解除的確認視窗也依此切換說明，並寫明已代為結案的單不會重開）或「代為結案為『不處理』」（處理人只收「代為結案」，需「交辦單通知」開啟，結案不停派：靜音期間不派，迄日後再出現會重新派工）。
   - 靜音中：問題不列在清單、卡片、排行，不進待辦，不派工，分析側標為已抑制（不拉抬日風險、不進 AI 敘事、不觸發負責人通知）。到期後，區間內的日子維持已有結論，區間前未處理的日子回到待辦。
   - 既有進行中交辦單可選暫停（到期自動恢復）或代為結案為不處理（需 `Assign`＋`Handle`）。
6. **解除結論之非回滾特性**：
   - 點選「解除結論」僅會清除 `IssueProfile` 上的結論欄位並將 `AutoApply` 設為 false，未來新發生的事件不再自動套用。
   - 過去已經自動套用並寫入資料庫的歷史主機日紀錄**不會回滾**（誠實保留歷史事實）。若要修改歷史紀錄，需手動至問題查詢頁進行批次或個別狀態變更。
7. **稽核軌跡**：
   - 新增/變更負責人：記錄動作 `issue_owner_update`，記錄變更前後之負責人帳號名單與備註。
   - 設定機房結論：記錄動作 `issue_owner_update`，摘要註明結論類型、原因與是否自動套用。
   - 解除機房結論：記錄動作 `issue_owner_update`，摘要註明「解除問題 {source} {eventId} 的機房結論」。
   - 刪除問題設定：記錄動作 `issue_owner_delete`（畫面名稱「刪除問題負責人」），摘要註明原負責人名單。
   - 靜音：記錄動作 `issue_mute`（「靜音問題」）；解除：`issue_unmute`（「解除靜音」）。

## 常見問答與邊界狀況（Q&A）

- **Q: 為什麼新增問題設定時沒有看到設定機房結論的選項？**
  - **A**: 負責人管理與機房結論是兩支職責分立的 API。新增模式下系統尚未持有該問題的 `(Source, EventId)` 主鍵，因此機房結論區塊在新增時隱藏。請先儲存負責人規則，建立問題設定後，再次點選列表的「編輯」按鈕即可在彈窗下方看到並設定機房結論。
- **Q: 新增問題設定時「儲存」不能按，顯示「這個問題已有設定。」，怎麼辦？**
  - **A**: 同一個問題只有一筆設定，再新增一次會蓋掉原本的負責人與備註，所以擋下。點選「開啟現有設定」就能在同一個視窗修改。
- **Q: 「新增規則」為什麼不能按？**
  - **A**: 近期問題與使用者清單還沒讀到，讀到之後才會啟用。清單寫「載入失敗」時按「重試」。
- **Q: 解除機房結論後，以前被自動標記為「已知雜訊」的主機日會變回「未處理」嗎？**
  - **A**: 不會。系統的設計原則是誠實留痕，歷史已寫入的結案狀態不會自動回滾。解除結論只會讓「未來新出現的主機日」不再自動套用。若要修改過去的紀錄，請到問題查詢頁使用篩選與統一標記功能進行狀態翻案。
- **Q: Linux 問題在介面上該如何設定 Event ID？**
  - **A**: Linux 事件日誌在架構上無 Event ID，系統內部以 `0` 作為識別。在手動新增 Linux 問題時請在 Event ID 欄位填入 `0`，前端列表與標籤會自動格式化為純來源名稱（例如 `sshd`），不會顯示無意義的 `(0)`。
- **Q: 刪除問題設定後，該問題產生的告警會由誰處理？**
  - **A**: 刪除問題設定後，該問題不再有跨主機的專屬負責人，夜間分析產生的告警會落回「主機負責人」規則處理（若該主機有設定負責人）。若該問題曾設定過機房結論，刪除問題設定時機房結論也會一併被移除。
