# FEEDBACK 第 84 輪規劃：AI 寫回後主機日退回「PRTG 待補」、本機來源主機日永遠待補、校準數值匯出超過容量上限

> 狀態：規劃完成，待使用者確認第 9 節的待決事項後開始實作
> 基準：dev@738e3483（1.0.83.2；測試基線 Windows 13,254 通過／16 略過、macOS 13,239 通過／31 略過）
> 來源：使用者於 2026-12-14 提供正式站台（1.0.82.2，自本機搬到伺服器 IIS）的排程作業診斷匯出、三張畫面截圖，以及 12-13 資料日 13 台主機的工作流帳本內容。
> 分支：`feature/feedback-84`（自 dev 開出）。版號 1.0.84.0。

## 1. 目的

站台排程每天成功，但畫面給的訊號與實際不符，另有一個功能完全不能用：

1. 執行總表寫「全部成功」，展開後 13 台有 9 台是「仍有待補・PRTG 待補・案件 待補」。這 9 台正好是 AI 有分析的主機日。
2. 本機來源的主機日（站台自己那一台）永遠停在「PRTG 待補」，沒有任何動作能讓它完成。
3. PRTG 維護頁「校準數值匯出」按重新計算後顯示載入失敗，四張卡全部停在「尚未計算」，匯出也無法使用。

三件都與搬到 IIS 無關，dev（1.0.83.2）同樣存在。

**完成的定義**：第 7 節逐項驗收對照表每一列通過；改到的畫面在五個寬度下六項量測為 0；兩個平台全量測試綠。

### 不在本輪的項目（環境設定，由使用者在站台處理）

| 現象 | 處理 |
|---|---|
| 12-09 起每天一筆「讀取 Security 記錄檔被拒」 | IIS 應用程式集區帳號加入本機「Event Log Readers」群組 |
| 12-09～12-11 數值快照停止（服務帳號無法存取復原目錄） | 12-12 起未再出現；到 PRTG 維護 > 鏡像狀態確認 |
| 主機對應「未對應 2 台、名稱不一致 10 台」 | 到 PRTG 維護頁檢視對應 |
| 「PRTG 密碼」舊密文解不開 | 已非目前認證方式，到設定頁清空或忽略 |

## 2. 批次總覽

| 批次 | 內容 | 規模 | 相依 |
|---|---|---|---|
| A | AI 段的報告來源註記不再改到父指紋；已被重設的主機日一次性對帳 | 中（紀錄模型一欄、寫回點、讀取端合併、對帳、測試） | 無 |
| B | 「這個主機日需不需要 PRTG 腿」收成單一判定；本機來源顯示不適用 | 小到中（一個判定、四個寫入點、測試） | 在 A 之後（同一檔案） |
| C | 校準數值匯出：殘留歷史的載入方式與容量、單項超限不拖垮其他三項、錯誤狀態版面 | 中（服務、控制器、頁面模組、量測情境） | 無 |

順序：A → B → C。A 與 B 都改 `HostDayWorkflowState.cs`，不並行；C 檔案不重疊，可與 A／B 並行（各自 worktree）。

### 階段與實作方式

一個階段是一次可獨立驗收、獨立 commit 的變更，實作與測試同一階段；每段驗收通過就 commit 並 push，再開下一段。

| 階段 | 內容 | 實作 | 驗收篩選（第 8 節） |
|---|---|---|---|
| 0 | 開輪：本文件、版號 1.0.84.0 | 主代理 | 守門 |
| A1 | 註記改放獨立欄位、寫回不動父指紋欄位、讀取端合併 | 主代理先寫會紅的測試；Sonnet 5.5 subagent 實作 | 篩選 A＋守門 |
| A2 | 已被重設的主機日一次性對帳、升級機制登錄 | Sonnet 5.5 subagent | 篩選 A＋守門 |
| B | PRTG 腿適用性單一判定 | 主代理 | 篩選 A＋守門 |
| C1 | 殘留歷史載入與容量、單項超限的隔離 | 主代理先寫會紅的測試；Sonnet 5.5 subagent 實作 | 篩選 C＋守門 |
| C2 | 校準卡錯誤狀態版面與訊息 | 主代理（套 `ui-ux-pro-max`） | 篩選 C＋前端篩選＋量測 |
| 收官 | 逐項核對第 7 節、現行文件與 BACKLOG 同步、兩平台全量 | 主代理 | 全量 |

## 3. 批次 A：AI 寫回不得讓主機日退回待補

### 現況與核對結果

| 項目 | 結果 | 證據 |
|---|---|---|
| 9 台待補主機日是「父紀錄被判定為已變更」而重設 | ✅ | 帳本：`DecisionVersion` 2、`Prtg` Waiting、`PrtgFailure` 與 `PrtgAttemptAtUtc` 皆 null、`CasePlanClosed` false、`ParentCompletedAt` 等於 NetIQ 嘗試時間。只有 `ParentSucceeded`／`ApplyRecoveredParentSuccess` 的「已變更」分支會留下這個組合 |
| 4 台完成的主機日沒有被重設 | ✅ | `DecisionVersion` 1、AI 停用（低風險日，AI 沒寫回） |
| AI 寫回會改到父指紋涵蓋的欄位 | ✅ | `EfAnalysisRecordStore.TryAttachAiResult` 把 `UncoveredChecksAddendum` 加進 `record.UncoveredChecks`；`HostDayWorkflowFingerprint.ParentFingerprint` 含 `UncoveredChecks` |
| 每個有 AI 的可處理主機日都會有註記 | ✅ | `LogAnalysisService.RetryAiAsync`：有風險事件暫存且產出報告時加「本報告原始 log 來自有界風險事件暫存…」，沒有暫存且風險可處理時加「…原始 log 佐證從缺」 |
| 加上註記後，工作流還原會重設 PRTG 腿與案件腿 | ✅ 已實測 | 探針測試（macOS、SQLite 檔案型、兩句註記各一例、紀錄為人工建構的中風險空問題主機日）：指紋改變、`Prtg` Waiting、`CaseState` Waiting、`CasePlanClosed` false、`DecisionVersion` 2、`PrtgAttemptAtUtc` null，與站台帳本逐欄相同 |
| 重設由誰觸發 | ⚠️ 未分辨 | 兩條路徑都成立且結果相同：`HostDayWorkflowRecoveryHostedService`（每 15 分鐘，`ReconcileAuthorityRecord`）或下一趟 AI 排程的 `RestoreFromRecord`。修法不依賴是哪一條 |
| 既有測試沒涵蓋 | ✅ | `WorkflowParentFingerprintRoundTripTests` 只比對寫入與讀回，沒有「AI 寫回之後」的案例 |
| 郵件內容指紋也含 `UncoveredChecks` | ⚠️ 未實測 | `ForRecordWithIdentity` 含這一欄，`ForMailContent` 經它計算。站台郵件停用，沒有觀察到重寄；A1 以測試確認 |
| 「從缺」註記的用詞與現行流程不符 | ✅ | 文字寫「因執行取消而延後補寫」，但報告現在一律由 AI 排程產生，正常流程也會出現這句 |

寫入 PRTG 腿的全部入口（已 grep `state.Prtg =` 與 `SetPrtg(`）：`ParentSucceeded`、`ParentFailed`、`ParentDeleted*`、`SetPrtg`（呼叫端 `PrtgDailyPipeline` 收尾與 `HostDayPostProcessor`）、標記與解除恢復等待、`ApplyRecoveredParentSuccess`、`ApplyRecoveredParentFailure`、`ApplyRecoveredPrtg`。

### 根因

父指紋的定義是「統計段定案的內容」，但 AI 段把自己才知道的報告來源註記寫進同一個欄位。內容其實沒有重新分析，工作流卻看到父紀錄變了。

### 定案

1. AI 段的註記改放紀錄上的獨立欄位（暫定名 `ReportNotes`），`TryAttachAiResult` 不再寫 `UncoveredChecks`。父指紋、郵件內容指紋、報告輸入指紋都不含這個新欄位。
2. 顯示與報告端需要「未涵蓋檢查＋註記」的地方，一律經同一個合併出口取得，畫面與報告看到的內容與現在相同。實作前先 grep `UncoveredChecks` 的全部讀取端（Core 與 Web 共約 31 處引用），逐一決定走合併出口或只讀統計段內容。
3. 報告草稿驗證（`ForReportInput` 比對）在同一個交易內仍要成立：草稿是以「含註記的內容」組出來的，改欄位後兩邊要用同一種內容計算。
4. 既有紀錄不搬移：註記已在 `UncoveredChecks` 裡的舊列維持原樣，它們存下的指紋已是含註記的值，不會再變。
5. 「從缺」註記改成不提取消的說法（暫定：「本日風險事件暫存沒有合格事件，報告的原始 log 佐證從缺」）。
6. 已被重設的主機日一次性對帳（原 BACKLOG「已卡在 PRTG 待補的過去主機日不會自動回復」，觸發條件已成立）：
   - 對象：`Prtg` Waiting、`PrtgFailure` 與 `PrtgAttemptAtUtc` 皆 null、`DecisionVersion` 大於 1、父紀錄成功且指紋與目前紀錄相符的主機日。
   - 只在「該資料日的 PRTG 評估有完成紀錄」時把 PRTG 腿補成成功；沒有完成紀錄的維持待補。判定來源以執行紀錄的逐日 PRTG 結果為準，實作前確認該資料保留多久，超出保留期的主機日算「無法判定」，不補。
   - 案件腿：依目前紀錄重算案件意圖與處置。重算不得建立新案件或重新派工，只補回工作流的追蹤狀態；實作前確認現有程式有沒有「只記錄、不建案」的入口，沒有就停下回報。
   - 對帳不推進 `DecisionVersion`、不重設 AI 腿與郵件腿。
   - 完成旗標登錄到診斷匯出的升級機制清單；啟動後背景執行、分批、可取消。

### 測試／驗收

- 兩句註記各一例：統計段落庫 → PRTG 腿成功 → 案件意圖記錄 → AI 寫回（真實 `TryAttachAiResult`）→ 讀回 → `RestoreFromRecord` 與 `ReconcileAuthorityRecord` 各跑一次，PRTG 腿仍是成功、`DecisionVersion` 不變、案件腿不變。未修正的建置必須紅。
- 邊界另一側：統計段內容真的改變（重跑 NetIQ 後 `UncoveredChecks` 不同）時，父指紋仍會改變、腿仍會重設。
- AI 寫回前後 `ForMailContent` 相同；即時通知與每日信的意圖鍵不因 AI 寫回而改變。
- 詳情頁與風險報告仍顯示註記（合併出口）；註記為空時顯示內容與現在逐字相同。
- 舊列（註記在 `UncoveredChecks` 內）讀回後顯示不重複同一句。
- 對帳：符合條件且有完成紀錄 → 補成功；沒有完成紀錄 → 不動；`PrtgFailure` 有值（真的未評估）→ 不動；跑兩次結果相同；不產生新的案件列。
- 主代理對「父指紋不含新欄位」與「對帳條件」各做一個突變，確認測試轉紅。

## 4. 批次 B：PRTG 腿適用性只有一份判定

### 現況與核對結果

| 項目 | 結果 | 證據 |
|---|---|---|
| 本機來源主機日被復原服務標成待補 | ✅ | 帳本 `workflow_14_20261213`：`PrtgFailure` 為 `parent-not-eligible-for-prtg`。`ReconcileAuthorityRecord` 在 `!record.CanSupplementWithPrtg()` 時寫 Waiting |
| 本機來源永遠不合格 | ✅ | `DailyAnalysisRecord.CanSupplementWithPrtg` 只接受 `Prtg` 來源，或 `Netiq` 來源且嘗試狀態為成功 |
| 同一個主機日被不同寫入點寫成不同狀態 | ✅ | `HostDayPostProcessor` 與 `PrtgDailyPipeline` 收尾只看 PRTG 是否啟用，會寫成功；復原服務再改回待補，每次來回都推進 `DecisionVersion` 並重設案件腿（帳本 `DecisionVersion` 2、`CasePlanClosed` false） |
| 詳情已清除的舊主機日同樣不合格 | ⚠️ 未實測 | `CanSupplementWithPrtg` 以 `DetailPruned` 排除；是否被復原服務掃到要看掃描範圍，B 以測試確認 |
| NetIQ 部分取得的主機日不合格 | ✅ 合理 | 資料不完整，等重查；維持待補是正確語意 |

### 根因

「這個主機日需不需要 PRTG 腿」沒有單一判定：分析路徑與每日管線只看全站開關，復原路徑另外看紀錄來源，兩邊互相覆寫。

### 定案

1. 新增單一判定（放在 `HostDayWorkflowService` 或紀錄模型，實作時決定），四個寫入點共用：
   - PRTG 未啟用 → 停用。
   - 本機來源 → 不適用（腿狀態用既有的 `Disabled`，畫面顯示「不適用」）。
   - 詳情已清除 → 維持清除前的狀態，不改寫。
   - NetIQ 部分取得或失敗 → 待補（現況）。
   - 其餘 → 由該日 PRTG 評估結果決定（現況）。
2. 來回覆寫消失後，本機來源主機日的案件腿不再被重設。
3. 畫面文字沿用 `runs.js` 既有的 `not-required`＝「不適用」，不新增用詞。

### 測試／驗收

- 本機來源主機日：分析後、每日管線收尾後、復原服務後三個時點，PRTG 腿都是停用、就緒度「不適用」、`DecisionVersion` 不變、整體為完成。
- NetIQ 成功主機日的行為不變（既有測試）；NetIQ 部分取得仍是待補且原因碼不變。
- 詳情已清除的主機日經復原服務後 PRTG 腿與 `DecisionVersion` 不變。
- 站台上已是待補的本機主機日，升級後第一次復原或下一趟取數就轉為不適用（不需另做對帳）。

## 5. 批次 C：校準數值匯出

### 現況與核對結果

| 項目 | 結果 | 證據 |
|---|---|---|
| 失敗點 | ✅ | 畫面訊息「殘留歷史反序列化物件圖超過總量安全上限；完整回看未截斷。」出自 `CalibrationService.LoadHistoryForHosts` |
| 上限與估算 | ✅ | 上限 `ResidualHistoryObjectGraphBudgetBytes` 256 MB；每筆估「16 × JSON 字數＋128 × 節點數」（`PrtgCalibrationCaptureBudget.ValidateJson`） |
| 讀取範圍 | ✅ | 全部候選主機 ×「最早候選日往前 7 天到最晚候選日」，所有紀錄一次載入並留在記憶體到判定結束 |
| 站台實際資料量 | ❌ 未量測 | 13 台、紀錄保留 180 天；12-03 手動取數補了 311 個主機日。實際列數與 JSON 總字數要由第 9 節的查詢取得 |
| 一項超限，四張卡全部沒有結果 | ✅ | `WithAssessment` 依序算四項，第四項（殘留判定）擲 `CalibrationCapacityException` 時整個回應失敗；截圖四張卡皆「尚未計算」 |
| 錯誤狀態版面 | ✅ | 截圖：錯誤圖示與說明擠在「重新計算」按鈕右側，「重試」鈕孤立在下方 |

### 根因

殘留判定每次只需要「一台主機、一個候選日往前 7 天」的歷史，但實作把所有候選主機整段期間的完整紀錄一次載入，總量隨候選日的跨度成長，與單次判定需要的量無關。上限保護的是這個不必要的總量。

### 定案

1. 殘留歷史改成分段處理：一次只持有一段（暫定以主機為單位）的紀錄，判定完就釋放；容量上限套在單段與作業總預算，不套在全部主機的累計。判定結果必須與一次載入相同。
2. 單段仍超限時，該項回報「超過容量」並指出是殘留判定，其餘三項照常顯示與匯出摘要；完整匯出是否允許缺項沿用現有「指標未全數達標」的處理（勾選強制才匯出），不新增設定。
3. 一致性快照的保證不變：分段讀取仍在同一個資料庫快照內。
4. 錯誤狀態版面：錯誤說明、重試與「重新計算」的位置依 DESIGN-SYSTEM 的共用錯誤狀態出口；常駐錯誤訊息在重新計算成功後清除。訊息改成使用者看得懂的說法並附下一步。
5. 分段單位與上限數值在取得站台資料量後定案；資料量顯示單台主機就超限時，改為只投影判定需要的欄位（登入失敗明細等），本節回寫。

### 測試／驗收

- 以原實作為對照：固定種子產生多主機、多候選日的資料，分段與一次載入的判定結果逐項相同。
- 總量超過 256 MB 估算但單段不超的資料集：四項都有結果。未修正的建置必須紅。
- 單段超限：殘留判定標示超過容量，另外三項有結果；回應不是整體失敗。
- 邊界：候選日在段的第一天與最後一天、候選主機只有一台、沒有候選（0 筆）時顯示的內容與現在相同。
- 畫面：五個寬度六項量測為 0；先寫「錯誤狀態下重試鈕與說明同一區塊」的量測斷言，在未修正的建置確認紅。
- 重新計算成功後，先前的錯誤訊息不再顯示。

## 6. 明確不做

- 不調高 256 MB 上限來解決 C：總量會繼續隨保留天數成長。
- 不讓 PRTG 腿在父紀錄變更時沿用舊狀態（`PrtgFingerprint` 目前沒有寫入端，該分支不會成立）：屬另一個議題，記入 BACKLOG。
- 不處理第 1 節列出的環境設定項目。
- 不改「執行總表結論」的算法：A、B 完成後，結論與展開內容自然一致。

## 7. 逐項驗收對照

| 編號 | 驗收 | 批次 |
|---|---|---|
| V1 | AI 寫回後，主機日 PRTG 腿、案件腿、`DecisionVersion` 不變（兩句註記、兩條還原路徑） | A1 |
| V2 | 統計段內容改變時仍會重設 | A1 |
| V3 | AI 寫回前後郵件意圖鍵不變 | A1 |
| V4 | 詳情頁與報告仍顯示註記，舊列不重複 | A1 |
| V5 | 已被重設且該日評估完成的主機日補成完成；其他不動；不建新案件；可重複執行 | A2 |
| V6 | 本機來源主機日 PRTG 腿為不適用，三個時點一致 | B |
| V7 | 詳情已清除與 NetIQ 部分取得的主機日行為符合第 4 節定案 | B |
| V8 | 校準四項在總量超過舊上限時都有結果，判定與原實作相同 | C1 |
| V9 | 單段超限只影響殘留判定一項 | C1 |
| V10 | 校準錯誤狀態版面量測為 0，成功後訊息清除 | C2 |
| V11 | 兩平台全量綠；現行文件與 BACKLOG 同步 | 收官 |

## 8. 驗收篩選（已實跑命中數，2026-12-14，dev@738e3483，macOS）

| 名稱 | 篩選 | 命中 |
|---|---|---|
| 篩選 A | `WorkflowParentFingerprintRoundTrip|HostDayWorkflow|AnalysisRecordStoreContract|AiAnalysisHostedService|MailNotificationService|HostDayPostProcessor` | 273 |
| 篩選 C | `Calibration` | 106 |
| 守門 | `VersionRoundGuardTests|DocNarrativeGuardTests` | 12 |

各段另加：改前端時 `UiTests|JsModuleImport|BehaviorTests|ApiTimeout`；全專案掃描型守門 `Guard`；新增測試類別後回頭確認篩選命中數含新測試。

## 9. 待決事項

| 編號 | 問題 | 建議 | 影響 |
|---|---|---|---|
| D1 | 本機來源主機日的 PRTG 腿顯示什麼 | 「不適用」：本機來源本來就不併入 PRTG finding | B 的契約 |
| D2 | 已被重設的過去主機日要不要對帳 | 要：否則過去每個有 AI 的主機日永遠顯示待補 | A2 是否執行 |
| D3 | 校準單項超限時，其他三項是否照常顯示 | 照常顯示，並標明哪一項超限 | C1 的契約 |
| D4 | 站台資料量 | 請在站台 SQLite 執行下列查詢並貼回結果 | C1 的分段單位與上限 |

```sql
SELECT COUNT(*) AS rows, SUM(LENGTH(content_json)) AS chars, MAX(LENGTH(content_json)) AS max_chars,
       COUNT(DISTINCT host_id) AS hosts, MIN(record_date) AS first_day, MAX(record_date) AS last_day
FROM lf_daily_records WHERE detail_pruned = 0;
```

表名與欄位名稱已對照 `LfDbContext` 的對應（`lf_daily_records`、`content_json`、`detail_pruned`、`host_id`、`record_date`）。

## 10. 複檢

- 與既有設計的衝突：A 改變「AI 段註記存在 `UncoveredChecks`」的現行作法（DETECTION-SPEC／WEB-SPEC 若有敘述，收官同步）；B 推翻「本機主機日 PRTG 腿依全站開關」的現行行為，理由見第 4 節根因。
- 批次之間：A 與 B 同改 `HostDayWorkflowState.cs`，依序進行；A2 的對帳條件排除 `PrtgFailure` 有值的列，不會碰到 B 處理的本機主機日。
- 沒留下紀錄就離開的出口：A2 對「無法判定是否評估完成」的主機日不補，維持待補並計入對帳結果的統計，不靜默略過。
- 單向閘門：A2 的完成旗標只擋「整批掃描」；之後新產生的待補主機日走正常流程，不需要繞過。
- 收緊類改動：無。
- 未驗證處：重設的觸發路徑未分辨（不影響修法）；郵件重寄未實測；詳情已清除主機日是否被復原服務掃到未實測；站台資料量未量測。四項都已列入對應批次的驗收或待決。
- 複檢完成，無其他新增事項。

## 11. 執行紀錄

| 作業-階段 | 執行者 | 結果 | 驗收 | 落差與處置 |
|---|---|---|---|---|
| 0 | 主代理（Fable 5.2） | 規劃文件、版號 1.0.84.0 | 守門 12 通過 | — |
