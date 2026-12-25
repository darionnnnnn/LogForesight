# NetIQ 維護（AI 參考指引）

## 頁面基本資訊與存取架構

- **頁面路徑**：`/admin/netiq`。
- **存取權限**：需要 `Maintain` 能力（`Capability.Maintain`，admin 角色具備）。
- **後端端點**：
  - Sentinel 列表：`GET /api/admin/sentinels`，對應 `SentinelAdminController.List`。
  - Sentinel 儲存：`POST /api/admin/sentinels`，對應 `SentinelAdminController.Save`。
  - Sentinel 啟用切換：`PUT /api/admin/sentinels/{id}/active`，對應 `SentinelAdminController.SetActive`。
  - Sentinel 刪除：`DELETE /api/admin/sentinels/{id}`，對應 `SentinelAdminController.Delete`。
  - Sentinel 測試連線：`POST /api/admin/sentinels/test-connection`，對應 `SentinelAdminController.TestConnection`；結果與缺欄位提示顯示在編輯視窗內。
  - 節流參數讀取與儲存：`GET /api/admin/netiq/options`、`PUT /api/admin/netiq/options`，對應 `NetiqOptionsController` 與 `NetiqOptionsService`。
  - 網段掃描：`POST /api/admin/netiq/scan`，對應 `NetiqImportController.Scan`。
  - 匯入提交：`POST /api/admin/netiq/import`，對應 `NetiqImportController.Apply`。
  - 匯入日誌：`GET /api/imports/logs`。
  - 診斷啟動與狀態輪詢：`POST /api/admin/netiq/probe/start`、`GET /api/admin/netiq/probe/status`，對應 `NetiqProbeController` 與 `NetiqProbeService`。

## 頁籤一【設定（config）】詳細規範

### 1. Sentinel 清單（`#sentinel-list`）
- 頂部顯示 Sentinel 數量提示（`#sentinel-count`，`共 N 台`）。
- 按鈕「新增 Sentinel」（`#btn-new-sentinel`）：呼叫 `openSentinelModal(null)`。
- 表格欄位：
  1. `名稱`：`s.name`。
  2. `連線位址`：`s.baseUrl`。
  3. `作業系統`：`s.os === 'linux' ? 'Linux' : 'Windows'`。
  4. `探索帳密`：若密碼狀態（`credentialState`）為 `undecryptable`（密文存在但用目前金鑰解不開，金鑰檔與資料庫不相符）先顯示紅色徽章「密碼無法解密」（滑鼠提示「金鑰檔與資料庫不相符，請編輯後重新輸入密碼」），此判斷優先於下一條，因為 `canDiscover` 只看欄位非空；否則若 `canDiscover` 為 true 顯示綠色徽章「已設定」；若 `hasPassword` 但缺帳號顯示「缺帳號」；否則顯示「未設定」。
  5. `主機數`：轄下關聯之主機總數。
  6. `狀態`：`active` 為 true 顯示綠色徽章「啟用」；false 顯示灰色徽章「停用（暫停輪巡）」。
  7. `操作`：
     - `編輯` 按鈕：開啟 `#sentinel-modal`。
     - `啟用 / 停用` 按鈕：呼叫 `PUT /api/admin/sentinels/{id}/active`。
     - `刪除` 按鈕：若 `hostCount > 0` 彈出警告「轄下有 N 台使用中的主機，刪除後這些主機會停用並標記為孤兒（可於主機頁重新綁定到其他 Sentinel，歷史紀錄不受影響）。確定要刪除嗎？」，確認後呼叫 `DELETE`。

### 2. Sentinel 編輯彈窗（`#sentinel-modal`）
- `#sentinel-name`：名稱（文字，必填）。
- `#sentinel-base-url`：連線位址（例如 `https://sentinel.corp.local`）。
- `#sentinel-username`：探索帳號。
- `#sentinel-password`：探索密碼（write-only 欄位，留空表示沿用既有密碼不變更）。密碼無法解密時，欄位下方提示改寫「已儲存的密碼無法解密（金鑰檔與資料庫不相符），請重新輸入。」，不重新輸入就不會恢復。
- `#sentinel-os`：作業系統下拉選單（`windows` / `linux`）。
- `#sentinel-use-esm`：以 ESM 事件來源目錄探索（核取方塊）。
  - ESM 目錄包含已註冊但目前無事件回報的主機完整清單。
  - 需要帳號具備 ESM 唯讀權限；若未具備權限，掃描時會自動降級為一般事件掃描並附帶警告。
- `#sentinel-test-connection`：「測試連線」按鈕。
  - 呼叫 `POST /api/admin/sentinels/test-connection`。
  - 密碼留空時會沿用後端已儲存之密碼進行測試。
  - 測試結果顯示於 `#sentinel-test-result`，包含成功/失敗訊息與往返耗時（毫秒）。
- `#sentinel-save`：儲存按鈕。

### 3. 連線與節流參數表單（`#netiq-options-form`）
對應 `NetiqOptions` 模型。讀到目前的設定之前「儲存」不能按；讀取失敗時欄位上方顯示「載入失敗」與「重試」（空白的欄位存下去會清掉信任的憑證指紋）。節流間隔到單台查詢平行度八個欄位收在「進階」揭露（預設收合，欄位驗證失敗或網址錨點指向其中欄位時自動展開）：
- `#opt-query-delay`（`queryDelayMs`）：節流間隔（0~60000 毫秒），每次 REST API 呼叫之間的等待時間。
- `#opt-page-size`（`pageSize`）：單頁筆數（1~5000）。
- `#opt-max-results`（`maxResultsPerJob`）：單一查詢最多筆數（1~10000000），超過時截斷防爆量。
- `#opt-timeout`（`timeoutSeconds`）：逾時秒數（1~3600 秒）。
- `#opt-retry-count`（`retryCount`）：失敗重試次數（0~20 次）。
- `#opt-backfill-days`（`backfillDays`）：每次執行回望天數（1 至有效上限；有效上限＝歷史資料保留天數與 365 取小，`NetiqOptions.GetEffectiveBackfillDaysLimit`，畫面提示會顯示目前上限），每台主機執行時往回檢查缺漏天數（已完成者略過）。正式環境建議為 1。
- `#opt-max-parallel-servers`（`maxParallelServers`）：同時處理幾台 Sentinel（1~3），硬性上限為 3（同進程架構限制）。
- `#opt-max-parallel-queries`（`maxParallelQueriesPerServer`）：單台 Sentinel 內查詢平行度（1~4）。
- `#opt-allow-invalid-certs`（`allowInvalidCertificates`）：略過憑證驗證（核取方塊）；有填信任指紋時不生效，沒填又勾選時健康頁列為需要注意。
- `#opt-trusted-cert`（`trustedCertificateSha256`）：信任的 Sentinel 憑證指紋（SHA-256，單一指紋內可含冒號或空白，存成大寫無分隔）。欄位是多行輸入，可填多個指紋（一行一個，或以逗號、分號分隔，存成逗號分隔），任何一個相符即信任；任何一項格式不對整欄儲存被拒。套用於全部 Sentinel；有填時只接受指紋在清單內的憑證。Sentinel 編輯表單的「測試連線」結果下方顯示伺服器出示的指紋；指紋不符時失敗訊息指明並附新指紋。
- `#opt-offline-demo`（`useOfflineDemoData`）：使用離線示範資料（僅非 Production 環境可見，容器 `#opt-offline-demo-wrap`；開啟時顯示黃色徽章 `#opt-offline-demo-badge`「示範資料開啟中」）。
- `#opt-chat-live-fetch`（`chatLiveFetchEnabled`）：詢問 AI 查無暫存時即時向 Sentinel 查詢現場事件（容器 `#opt-chat-live-fetch-wrap`，僅在 AI 服務可用時顯示；全站併發限制 1、快取 10 分鐘，僅對 NetIQ 主機有效）。
- `#netiq-options-save`：儲存按鈕，呼叫 `PUT /api/admin/netiq/options`。
- `#netiq-options-updated`：顯示最後更新時間與更新者名稱/帳號。

## 頁籤二【匯入（import）】詳細規範

由獨立模組 `netiq-import-wizard.js` 管理：

### 1. 掃描選擇器（`#netiq-scan-picker`）
- `#scan-sentinel-select`：Sentinel 下拉選單，過濾僅列出啟用、帳密齊備且密碼可解的（`active && canDiscover && credentialState !== 'undecryptable'`；`canDiscover` 只看欄位非空，所以另外排除 `undecryptable`）。沒有可選項時不顯示下拉，依原因寫一句提示：有啟用且帳密齊備、但密碼解不開的寫「有 Sentinel 的密碼無法解密，請至「設定」分頁重新輸入密碼。」，其餘寫「目前沒有帳密齊備且啟用中的 Sentinel，請至「設定」分頁補上探索帳密。」。後端對解不開的 Sentinel 仍保留錯誤「Sentinel「名稱」的密碼無法解密（金鑰檔與資料庫不相符），無法主動掃描。請到「設定」分頁編輯該 Sentinel 重新輸入密碼。」作為保險；診斷分頁的下拉則照常列出並在名稱後標「（密碼無法解密）」，執行診斷時輸出「密碼無法解密…略過」。夜間取數對這台不建連線、不送請求，轄下主機計失敗主機日。
- `#scan-subnet-input`：網段輸入框（必填，支援前綴如 `192.168.0` 或 CIDR `192.168.0.0/24`）。
- 掃描前可選「掃描粒度」（「每段 254 台（預設）」／「每段 62 台（最細）」；事件量大的網段選細粒度可避免安靜主機被吵雜主機擠掉，代價是掃描較久）與「併發」（「單一查詢（預設）」／「同時 2 個查詢」／「同時 3 個查詢」）。
- 點選「掃描匯入」呼叫 `POST /api/admin/netiq/scan` 建立掃描工作（回傳 `jobId`），再輪詢 `GET /api/admin/netiq/scan/{jobId}` 取得 `NetiqScanResultDto`（可取消），並開啟精靈 Modal `#netiq-wizard-modal`。

### 2. 掃描匯入精靈 Modal（`#netiq-wizard-modal`）
- **步驟一：網段主機勾選（`#wizard-pane-subnets`）**：
  - `#wizard-coverage-note`：顯示掃描涵蓋說明（告知僅涵蓋掃描窗口內有事件回報者）。
  - `#wizard-warnings`：若有警告（如 ESM 權限不足降級警告）以警示方塊列出。
  - `#wizard-select-new`：「全選新主機」按鈕（重設勾選：新主機與可復活主機設為 checked，既有使用中主機設為 unchecked）。
  - `#wizard-select-none`：「全不選」按鈕。
  - 網段摺疊清單（`<details>`，若單一網段主機數超過 20 台預設摺疊）：
    - Summary 標題顯示 CIDR、總台數、已登錄數（其中幾台停用中）、可復活數、已併入數，並具備網段全選核取方塊。
    - 主機方格（Grid 排版）：顯示 `IP 主機名稱`，並依狀態附上徽章：
      - `已登錄`（`host.exists`）：既有主機，預設不勾選。
      - `停用中`（`host.inactive`，取代「已登錄」徽章）：既有主機目前停用，預設不勾選；勾選匯入會重新啟用，頁尾提示會寫出台數。
      - `可復活`（`host.orphanOverlap`）：原屬其他 Sentinel 因刪除/移除而停用之主機，預設勾選。
      - `已併入`（`host.merged`）：已併入別台主機，不能勾選，「全選新主機」也不會勾到；要分開使用請先到「系統管理 > 主機」解除合併。
- **步驟二：群組指派（`#wizard-pane-groups`）**：
  - `#wizard-os`：作業系統下拉選單（`windows` / `linux`，預設為該 Sentinel 之 OS，僅影響本次新增主機）。
  - `#wizard-tier`：分級下拉選單（`core` / `standard` / `test`，預設為 `standard`，僅影響本次新增主機）。
  - 作業系統、分級、群組與授權都只作用在本次新增主機：一台新主機都沒勾時，作業系統、分級與授權不顯示；沒有勾到新主機的網段寫「只有既有主機，群組不變」、沒有下拉。
  - 群組清單載入完成前「完成匯入」停用；讀取失敗時顯示「載入失敗」與「重試」。按「上一步」再回來，已選的群組、名稱與授權勾選都保留；重新掃描才清空。
  - 網段群組對應清單（`#wizard-group-assign`）：
    - 下拉選項包含「既有群組」（`existing:{groupId}`）、「＋ 建立新群組…」（`new`）與「未分組（僅 admin 可見）」（`skip`）。
    - 沒有任何主機群組時預設 `new`；已有群組時不預選，沒選就不能完成。
    - 選擇建立新群組時展開名稱輸入框，先帶入網段（可改）；同名群組會沿用既有的。
  - 使用者群組勾選（`#wizard-access-checks`，選填）：匯入成功後以 `PUT /api/admin/access/{userGroupId}` 授權勾選的群組檢視本次新增主機所在的主機群組，只增不減。
- **提交匯入（`wizardSubmitImport`）**：
  - 呼叫 `POST /api/admin/netiq/import`，送出 Token、選取之 IP 清單、網段群組指派、OS 與 Tier。每個有勾選主機的網段都要有一筆指派（不分組送 `skip`），少一筆就回 400、什麼都不寫入。
  - 送出中「上一步」停用、「取消」改寫「關閉」；關閉視窗不會取消匯入，請留在這一頁，完成後會跳出通知（勾選的授權由這一頁接著送出，離開就不會送）。這時另開掃描會提示「上一批匯入還在進行，完成後再掃描」。
  - 匯入成功後顯示完成畫面（匯入台數、分組與授權了哪些主機群組），並自動重載 Sentinel 清單與掃描日誌。
  - 伺服器明確拒絕（HTTP 4xx）時通知寫「這次沒有匯入：原因」，視窗還開著就能再送一次。這句只說這一次：先前那一次沒收到結果時，那一次可能已經匯入，有勾使用者群組就另寫「勾選的使用者群組還沒有授權。」；先確認主機已經匯入，再到「群組與授權」授權。
  - 原因是「掃描結果已逾期或不存在，請重新掃描。」時：掃描結果保留 30 分鐘（匯入成功後從匯入那一刻重新起算），站台重新啟動也會清掉。重新掃描就看得到哪些已經登錄。
  - 沒有收到完整的結果（斷線、代理逾時、HTTP 5xx、回應傳到一半）時不說失敗，因為主機可能已經匯入。視窗還開著，通知寫「沒有收到匯入結果，主機可能已經匯入。請再按一次「完成匯入」確認，不會重複匯入；持續失敗請聯絡系統管理員。」：同樣的內容再送一次會得到上一次的結果，勾選的授權也會接著送。視窗已經關掉時改寫「重新掃描就看得到哪些已經登錄。」，有勾使用者群組時另寫「勾選的使用者群組還沒有授權。」。
  - 一批掃描結果只能匯入一次。匯入過之後改了內容再送，會回「這批掃描結果已經匯入過，這次的修改沒有套用。要匯入其他主機，請重新掃描。」（HTTP 409）。已匯入主機的群組到主機頁改。
  - 勾了授權卻沒做到時通知寫「已匯入，但授權未完成」並附連結：授權失敗連到「授權矩陣」頁籤；新增的主機都沒有分組時連到「主機群組」頁籤（沒有分組的主機在授權矩陣裡找不到，要先加進主機群組）。

### 3. 最近的掃描匯入紀錄（`#netiq-import-logs`）
- 列出 `kind === 'Netiq'` 的匯入紀錄。
- 欄位包含時間、來源、操作者、結果（新增/更新/復活數及新建群組名稱）。
- 附「全部匯入紀錄」按鈕連結至 `/admin/imports`。

## 頁籤三【診斷（probe）】詳細規範

### 1. 輸入與控制項
- `#probe-sentinel`：Sentinel 下拉選單（必選）。
- `#probe-sample-ip`：樣本 Windows IP（選填，用於核對主機歸屬鍵、頻道覆蓋、時間邊界）。
- `#probe-sample-linux-ip`：樣本 Linux IP（選填）。
- `#probe-start`：「執行診斷」按鈕。
  - 點選後呼叫 `POST /api/admin/netiq/probe/start`，將按鈕設為 disabled。
  - 背景啟動非同步診斷工作，前端啟動輪詢（每 2 秒向 `GET /api/admin/netiq/probe/status` 查詢狀態）。

### 2. 狀態與輸出
- `#probe-state`：顯示執行狀態與進度訊息（執行中顯示 Spinner 與最新步驟訊息；完成後顯示上次執行時間與成功/錯誤狀態）。
- `#probe-output`：唯讀 `<textarea>`，以等寬字體顯示診斷詳細輸出日誌（自動捲動至底部）。
- `#probe-copy`：「複製」按鈕，點選將診斷輸出內容複製至剪貼簿。

## 常見問答與邊界狀況（Q&A）

安全欄位形狀探測使用 `POST /api/admin/netiq/probe/metadata/start`，狀態沿用 `GET /api/admin/netiq/probe/status`，需要 Maintain；`mode=metadata-shape` 的輸出顯示在獨立唯讀文字框。固定一小時、三事件、一頁、12 次 HTTP、每回應 512 KiB、報告 32 KiB、整輪 30 秒，與一般診斷共用 busy gate。報告只含欄位形狀及版本／查詢 UTC 窗口，來源值與例外明細不外洩；超限必須失敗。結果不能授予原生參照、資源語意、來源時基或正式規則資格。

- **Q: 刪除一台 Sentinel 後，原本掛在該 Sentinel 下的主機會遺失嗎？**
  - **A**: 不會遺失。刪除 Sentinel 時，其轄下主機會被設定為停用（`Active = false`）並標記為孤兒主機（`Orphan = true`），過往的所有分析紀錄與稽核軌跡完全保留。管理員可在「系統管理 > 主機」頁中將孤兒主機重新綁定至其他 Sentinel，或在網段掃描精靈中透過「可復活」勾選重新啟用。
- **Q: 為什麼網段掃描時，某些確定在線上的主機沒有被掃描出來？**
  - **A**: NetIQ 事件掃描原理是向 Sentinel 查詢在掃描窗口（近 24 小時等）內有上報事件的日誌來源。若主機雖然開機但在該時段內完全沒有產生並傳送事件至 Sentinel，事件掃描將無法取得該 IP。若帳號具備權限，可開啟「以 ESM 事件來源目錄探索」；若無 ESM 權限，請至「系統管理 > 主機」頁手動登錄該主機。
- **Q: 連線與節流參數中的平行度設定可以調到多大？**
  - **A**: 「同時處理幾台 Sentinel」上限為 3，「單台內查詢平行度」上限為 4。由於分析排程與網站前端 UI 在架構上運行於同一伺服器行程內，若平行度設得過高會耗盡行程執行緒資源，導致前端網頁操作卡頓，因此系統設有硬性上限。
- **Q: 什麼是「可復活」主機？**
  - **A**: 當某台主機過去曾隸屬於某台 Sentinel，後來因該 Sentinel 被刪除或主機被移除而處於停用孤兒狀態時，在後續網段掃描中若再次掃描到該 IP，系統會為其標註「可復活」徽章，並預設勾選。匯入時會自動將其恢復啟用並綁定至當前 Sentinel；原有的群組、作業系統與分級都不變。
- **Q: 掃描結果裡的「停用中」和「可復活」有什麼不同？**
  - **A**: 兩者匯入後都會重新啟用。「停用中」是管理員自己停用的主機，預設不勾；「可復活」是因為原本的 Sentinel 被刪除而停用的主機，預設勾選。
- **Q: 為什麼有主機標「已併入」而且不能勾？**
  - **A**: 它已經併入別台主機，紀錄歸在那一台名下，也不會被輪巡。要分開使用，請先到「系統管理 > 主機」解除合併，再重新掃描。
