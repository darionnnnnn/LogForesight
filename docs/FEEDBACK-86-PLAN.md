# FEEDBACK 第 86 輪規劃：PRTG 快照重用 client 後連線逾時、快照失敗原因看不到、狀態變更「連續 0 筆」誤報

> 狀態：規劃中（初版，待使用者決定第 7 節的待決事項）
> 基準：dev@4c7ef8c5（1.0.85.5；測試基線 Windows 13,571 通過／17 略過、macOS 13,556 通過／32 略過）
> 來源：使用者於 2026-12-18 提供測試主機的系統健康畫面、排程作業頁診斷匯出（1.0.85.4，期間 12-05～12-18）與 `logs/error.log`（12-18 00:32～15:46）。
> 分支：`feature/feedback-86`（自 dev 開出）。

## 1. 目的

系統健康頁列出 5 項「需要注意」。逐項對照資料與程式後，2 項是程式問題，3 項是站台設定還沒做：

| 健康頁項目 | 判定 | 本輪處理 |
|---|---|---|
| PRTG 即時快照取樣不足（17 個小時） | 程式問題：快照服務長期重用同一個 PRTG client，重用後的新連線在 TLS 握手階段逾時；失敗原因也沒有進診斷 | 批次 A、B |
| PRTG 擷取可疑：狀態變更連續 4 次 0 筆 | 程式問題：計的是「新增」筆數，狀態平穩的日子本來就是 0 | 批次 C |
| PRTG、Sentinel 開了「忽略憑證錯誤」且沒填指紋 | 站台設定，判定正確 | 不改程式（第 8 節） |
| 13 台啟用主機沒有加入主機群組 | 站台設定，判定正確 | 不改程式（第 8 節） |
| 沒有啟用中的派工池群組 | 站台設定，判定正確 | 不改程式（第 8 節） |

### 完成的定義

1. 快照每一次 PRTG 作業（一輪快照，或輪外的範圍補抓）都用新的 client，作業結束就釋放；不再有跨輪存活的 PRTG client。
2. 快照整輪失敗或部分批次失敗時，失敗類別（連線建立逾時、等候回應逾時、HTTP 狀態、回應格式不符、憑證、其他）寫進每小時診斷，健康頁的「最常見原因」顯示這個類別。
3. 狀態變更不再因為「沒有新的狀態變化」被判成擷取可疑。
4. 各批驗收表逐列通過；兩個平台全量測試綠。
5. 實機驗收（第 9 節）：部署到測試主機 24 小時後，`error.log` 沒有快照的連線建立逾時，健康頁沒有取樣不足。

## 2. 核對結果

### 2a. 記錄檔統計（`error.log`，12-18 00:32～15:46）

- `PrtgSnapshotHostedService` 共 27 筆 ERROR：26 筆是**連線建立逾時**，1 筆（13:46）是**等候回應逾時**。
- 26 筆連線建立逾時的例外鏈都一樣：`TaskCanceledException` → `TimeoutException: A connection could not be established within the configured ConnectTimeout`，堆疊停在 `ConnectHelper.EstablishSslConnectionAsync` → `SslStream.ReceiveHandshakeFrameAsync`。
  - TCP 已連上，卡在 TLS 握手：送出 ClientHello 後，10 秒內（`OutboundHttp.cs:13` 的 `ConnectTimeout`）沒收到伺服器的握手回應。
  - 所以不是網路不通，也不是 PRTG 處理查詢太慢。
- 13:46 那筆的例外鏈是 `IOException`（`SocketException 995`，I/O 被中止）在 `HttpConnection.InitialFillAsync`：連線已建立、請求已送出，等回應時超過 PRTG 逾時設定，被本專案的期限權杖取消（`PrtgClient.cs:521`）。這是 PRTG 偶爾回得慢，與上面那 26 筆不同類。
- 除 13:46 那筆是「第 2 次連續失敗」外，其餘每筆都是「第 1 次連續失敗」。

### 2b. 失敗時間點的間隔

快照每 60 秒醒來一次，距上次嘗試滿 15 分鐘才跑一輪（`PrtgSnapshotHostedService.cs:568`），實際輪距約 15 分 14 秒。02:19～15:46 之間 25 個失敗間隔的分布：

| 間隔 | 次數 | 代表的輪序（依 2c 的 client 生命週期） |
|---|---|---|
| 約 30 分 28 秒（2 輪） | 20 | 新 client 成功 → 重用後第 1 輪失敗 |
| 約 45 分 44 秒（3 輪） | 4（06:07、07:23、08:09、13:30） | 新 client 成功 → 重用後第 1 輪成功 → 重用後第 2 輪失敗 |
| 16 分（1 輪） | 1（13:30 → 13:46） | 連線逾時後換新 client，這一輪是等候回應逾時 |

- **重用中的 client**：約 28 輪，24 輪連線建立逾時，4 輪成功。
- **剛換新的 client**：連線建立逾時的次數是 0。
- 如果失敗與 client 無關、各輪獨立，以約 46% 的失敗率，25 個間隔裡預期會出現十次左右「連續兩輪連線逾時」，實際是 0 次。

結論：**失敗只發生在重用的 client 上；換新的 client 一次都沒有連線建立逾時。** 這是本輪主修法的依據。

### 2c. 程式碼核對

| # | 主張 | 判定 | 證據 |
|---|---|---|---|
| P1 | 快照服務跨輪重用同一個 PRTG client | ✅ | `PrtgSnapshotHostedService.cs:1820-1843` `GetClient` 經 `SettingsBoundClient`，設定指紋不變就回同一個實例；註解寫明重用目的是避免「連線池與 TLS 握手每輪重來」。既有測試 `PrtgSnapshotHostedServiceTests.cs:3161` 守著這個行為 |
| P2 | 整輪失敗後丟掉 client，下一輪換新 | ✅ | `RecordFailure`（`PrtgSnapshotHostedService.cs:1777-1795`）第一行 `DisposeClient()`；部分批次失敗不走這裡（`:800-803` 只寫 Warn） |
| P3 | 重用 client 隔 15 分鐘後必須開新連線 | ✅ | `OutboundHttp.CreateHandler`（`OutboundHttp.cs:15-27`）只設 `PooledConnectionLifetime` 5 分鐘（`PrtgClient.cs:179`），閒置逾時用 .NET 預設 1 分鐘；15 分鐘後池內沒有可用連線 |
| P4 | 全站只有快照服務跨輪重用 PRTG client | ✅ | 普查 `PrtgClientFactory.Create`／`new PrtgClient(`：缺口補抓（`PrtgValueGapFillHostedService.cs:341`）、每日管線（`PrtgDailyPipeline.cs:136,162`）、結構同步、回填、探測、資源守門、範圍估算都是用完即丟。`SettingsBoundClient<…, PrtgClient>` 只有快照服務一處 |
| P5 | 這個環境每輪只有 1 批 | ✅ | 健康頁「每小時嘗試 4 批」對上每小時約 4 輪；目標數 ≤ 100（`PrtgSnapshotTargetResolver.BatchSize`）。所以每次失敗都是「整輪失敗」，例外會進 `error.log` |
| P6 | 健康頁顯示「部分批次查詢 PRTG 失敗」 | ⚠️ 文字與事實不符 | `PrtgSnapshotAlert.cs:53`：沒有原因碼、嘗試數多於成功數的小時一律記 `batch-failed`，標籤寫「部分」；這裡實際是整輪失敗。失敗路徑（`RecordFailure`）沒有寫原因碼進診斷（`PrtgSnapshotDiagnosticsStore.cs:25-75` 的原因碼目前只有跳過與「沒能在採樣間隔內完成」兩種會寫） |
| P7 | 失敗原因只在 `error.log`，診斷匯出看不到 | ✅ | 快照不在任何一趟執行裡，`RecordFailure` 的 `Log.Error` 不會被 `BatchRunRecorder` 收進訊號組；匯出的 `signalTotals.errorFatal` 為 0 |
| P8 | 狀態變更的新鮮度記的是「新增筆數」 | ✅ | `PrtgFetchService.cs:537` `stateChangesCount = rangeResult.TotalWritten`、`:550` 記進新鮮度；`:1345` 的輸出寫「新增 N 筆（其餘已存在）」 |
| P9 | 狀態平穩的日子新增筆數本來就是 0 | ✅ | 取數起點逐裝置從上次取到的位置接續（`PrtgFetchService.cs:1168-1170` `PrtgStateCoverage.ResumeFrom`），沒有新的上下線就沒有新列；`PrtgFreshnessStore.IsSuspicious`（`PrtgFreshnessStore.cs:59`）曾有資料且連續 3 次 0 筆就判可疑 |
| P10 | 漏抓狀態變化另有防線 | ✅ | 同步後依 PRTG 現況對帳（`PrtgFetchService.cs:541` `ReconcileWithMirror`），未收斂時整段記失敗（`:542-546`） |

### 2d. 前一輪口頭分析的更正

| 前面說的 | 更正 |
|---|---|
| 「一輪成功、一輪失敗交替」 | 大多數是；有 4 次是重用的 client 撐過一輪、第 2 輪才失敗（2b） |
| 「推測是 Windows TLS 依 handler 沿用連線階段（session resumption）」 | **未證實，而且證據變弱**：.NET 的 SChannel 認證控制代碼快取 `SslSessionsCache` 是整個行程共用的靜態字典，鍵沒有 handler 或主機名稱，新舊 handler 理論上共用同一份（dotnet/runtime main 的 `SslSessionsCache.cs`；client 端是否經這個快取查找沒有讀到原始碼）。重用為什麼會讓握手逾時，**機制目前不明**；修法依據是 2b 的實測行為，不依賴這個推測 |
| 「單批失敗的錯誤原文從來沒寫進記錄」 | 只對「一輪多批、部分失敗」成立。這個環境一輪 1 批，失敗都是整輪，原文有進 `error.log`；真正的缺口是**失敗類別沒進診斷、健康頁、匯出**（P6、P7） |
| 「一天 23 次失敗」 | 26 次連線建立逾時＋1 次等候回應逾時 |

## 3. 批次總覽

| 批次 | 內容 | 規模 | 相依 |
|---|---|---|---|
| A | 快照的 PRTG client 改為每次作業建立、作業結束釋放；連線建立逾時在同一輪換新 client 重試一次（待決 D1） | 小 | 無 |
| B | 快照失敗類別寫進每小時診斷，健康頁、維護頁與匯出顯示真正原因 | 中 | A（分類要分得出連線建立逾時） |
| C | 狀態變更不參與「連續 0 筆」可疑判定 | 小 | 無 |
| D | 部署說明補「沒有 git 的建置怎麼帶版本識別」（待決 D4） | 小 | 無 |

順序：A → B → C → D → 收官。A 是本輪主修；B 讓實機驗收看得到結果；C、D 彼此獨立。

### 階段與實作方式

一個階段是一次可獨立驗收、獨立 commit 的變更，實作與測試同一階段；每段驗收通過就 commit 並 push。同一個 checkout 一次只有一個實作代理。

| 階段 | 內容 | 實作 | 驗收 |
|---|---|---|---|
| 0 | 開輪：本文件、版號 1.0.86.0 | 主代理 | `VersionRoundGuardTests` |
| A1 | client 生命週期改為每次作業 | 主代理先寫會紅的測試；Sonnet 5.5 subagent 實作 | A1-1～A1-6 |
| A2 | 連線建立逾時的分類；同輪換新 client 重試一次 | 同上 | A2-1～A2-6 |
| B1 | 失敗類別寫進每小時診斷；健康頁與維護頁標籤 | Sonnet 5.5 subagent | B1-1～B1-7 |
| B2 | 排程作業頁診斷匯出帶快照每小時診斷（待決 D3） | Sonnet 5.5 subagent | B2-1～B2-4 |
| C1 | 狀態變更排除「連續 0 筆」判定 | Haiku 5.5 subagent | C1-1～C1-4 |
| D1 | 部署說明 | 主代理 | D1-1 |

## 4. 批次 A：快照 client 生命週期

### 定案（待使用者確認）

- **client 的存活範圍＝一次 PRTG 作業**：一次作業是一次 `WithOperationScopeAsync`（`PrtgSnapshotHostedService.cs:577` 的一輪快照，以及 `:441-466` 的輪外範圍工作）。作業內的快照查詢、範圍補抓、狀態補抓佇列共用同一個 client（維持 `PrtgSnapshotHostedServiceTests.cs:3134` 的行為）；作業結束（成功、失敗、取消、例外都算）就釋放。
- 不選「保留重用、只關掉 TLS 連線階段沿用（`AllowTlsResume = false`）」：機制未證實（2d），關掉後若仍失敗，這一輪等於白做；換新 client 的效果已有 2b 的實測支持。若 A 上線後仍有連線建立逾時，再把它列為下一步的實驗（第 9 節）。
- 成本：每 15 分鐘多一次完整 TCP＋TLS 握手。15 分鐘的輪距下，重用本來就拿不到池內連線（P3），省下的只有 TLS 連線階段沿用，而那正是出問題的地方。

### 推翻的舊設計

- `GetClient` 註解「每輪都建新的會讓連線池與 TLS 握手每輪重來」與測試 `設定指紋不變時重用同一個client_指紋改變才換新並釋放舊的`（`PrtgSnapshotHostedServiceTests.cs:3161`）。本輪改為「跨作業不重用」；該測試改寫成新契約（同一作業內同一實例、跨作業不同實例、作業結束後舊實例已釋放）。理由：2b。
- 設定指紋比對（`PrtgClientSnapshot`）在新契約下不再需要；`SettingsBoundClient` 仍由 AI、AD 使用，不動。
- PRTG-SPEC §3b 的快照段落補一句 client 生命週期（現行文件目前沒寫重用，只需新增）。

### 改動

- A1：快照服務在每次作業開始時建立 client、結束時釋放；`CurrentClient` 只在作業期間有值。`RecordFailure` 不再負責釋放（作業結束統一釋放）。站台關閉（`StopAsync`、`Dispose`）時若有作業中的 client 也釋放。
- A2（待決 D1）：同一批查詢在「連線建立逾時」時，釋放目前 client、建立新 client，同一批重試一次；重試成功該批算成功。只對連線建立逾時重試，等候回應逾時、HTTP 狀態、格式不符、憑證失敗都不重試（PRTG 慢或拒絕時重試只會加重負擔）。
- A2 的分類：必須以例外型別與權杖狀態判定「連線建立逾時」，不比對訊息字串（專案規則）。可行的判準（暫定，實作端可依實測推翻並寫進執行紀錄）：`SendAsync` 擲出 `OperationCanceledException`、本專案的期限權杖與呼叫端權杖都**沒有**取消、內層含 `TimeoutException`。`HttpClient.Timeout` 與期限權杖同值，兩者競爭時會出現哪一種例外，要在規格裡先實測再定。
- 分類結果放進 `PrtgClientException` 的失敗種類（`PrtgFailureKind` 新增一個值，或另一個欄位，實作端決定），B1 直接使用。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| A1-1 | 連續兩輪快照建立兩個不同的 client；第一輪結束後，第一個 client 送請求擲 `ObjectDisposedException`（經 `PrtgClientException` 包裝） | 單元測試；突變：拿掉作業結束的釋放 → 紅 |
| A1-2 | 同一輪內快照查詢、範圍補抓、狀態補抓佇列用同一個 client 實例 | 單元測試 |
| A1-3 | 輪外範圍工作結束後 client 已釋放 | 單元測試 |
| A1-4 | 作業中途擲例外或取消，client 仍被釋放 | 單元測試（兩種各一例） |
| A1-5 | 站台關閉時沒有遺留未釋放的 client | 單元測試 |
| A1-6 | `PrtgSnapshotHostedServiceTests` 全綠；改寫的只有 `:3161` 一個測試，其他既有斷言與新契約衝突時停下回報，不改斷言 | 定向測試 |
| A2-1 | 以替身 handler 模擬「第一次連線建立逾時、第二次成功」：該輪成功，`ConsecutiveFailures` 為 0，嘗試批數 1、成功批數 1 | 單元測試；突變：拿掉重試 → 紅 |
| A2-2 | 重試用的是新的 client（與第一次不是同一實例），舊的已釋放 | 單元測試 |
| A2-3 | 等候回應逾時、HTTP 500、格式不符、401：都不重試（只送 1 個請求） | 單元測試，每類一例 |
| A2-4 | 連線建立逾時重試後仍逾時：該輪失敗，只算 1 次連續失敗 | 單元測試 |
| A2-5 | 分類判準的兩側：連線建立逾時 → 歸為連線建立；期限權杖到期 → 歸為等候回應；呼叫端取消 → 往外擲取消，不歸為失敗 | `PrtgClientTests` 單元測試 |
| A2-6 | 守門：`UserFacingMessageGuardTests`、`BannedSymbols`（建置） | 定向測試 |

## 5. 批次 B：快照失敗原因看得到

### 定案（待使用者確認）

- 每輪快照失敗（整輪或部分批次）時，依 A2 的分類把原因碼寫進該小時診斷的 `ReasonCodes`。原因碼（暫定）：`prtg-connect-timeout`、`prtg-response-timeout`、`prtg-http-status`、`prtg-contract`、`prtg-credential`、`prtg-transport`。A2 重試後成功的另記 `prtg-connect-retried`（不算失敗、不影響取樣不足的計數，只讓實機驗收看得到重試發生幾次）。
- `PrtgSnapshotAlert.ReasonLabel` 補這些代碼的白話標籤；`batch-failed` 的標籤改成「查詢 PRTG 失敗（原因未分類）」，不再寫「部分」，因為整輪失敗也會落到這裡。
- 部分批次失敗的 Warn 行補上失敗類別（目前只寫「N 批查詢失敗」）。

### 改動

- B1：診斷寫入（`PrtgSnapshotDiagnosticsStore.Record`）新增失敗結果的記法（新的 outcome 或沿用既有 outcome 加原因碼，實作端決定）；`MostCommonReason` 自然取到新原因碼。健康頁快照卡、PRTG 維護頁鏡像狀態沿用 `LowSamplingText`，文字自動跟著變，不改版面。
- B2（待決 D3）：排程作業頁的診斷匯出新增一節「快照每小時診斷」，近 24 個完整小時，每小時：嘗試批數、成功批數、原因碼與次數、是否預期暫停。`meta.schemaVersion` 加 1；`guide` 補一段說明。去識別化：這一節只有計數與固定原因碼，不含感測器或主機。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| B1-1 | 整輪連線建立逾時 → 該小時 `ReasonCodes["prtg-connect-timeout"]` 為 1 | 單元測試 |
| B1-2 | 一輪 2 批、1 批 HTTP 500 → `prtg-http-status` 為 1，成功批數 1 | 單元測試 |
| B1-3 | 6 個取樣不足的小時都是連線建立逾時 → `LowSamplingText` 的最常見原因是連線建立逾時的白話標籤 | `PrtgSnapshotAlertTests` |
| B1-4 | 沒有原因碼、嘗試多於成功的小時 → 標籤是「查詢 PRTG 失敗（原因未分類）」；畫面與測試裡不再出現「部分批次查詢 PRTG 失敗」 | 單元測試＋`grep` 零命中 |
| B1-5 | A2 重試成功 → `prtg-connect-retried` 為 1，且該小時不因此算取樣不足 | 單元測試；邊界：成功輪數剛好 75% 的小時不算不足、少一輪就算 |
| B1-6 | 原因碼長度在 `MaximumReasonCharacters` 內；舊格式的診斷 blob 讀得進來 | 單元測試 |
| B1-7 | 健康頁守門：`HealthAttentionGuardTests`、`HealthPrtgSnapshotTests` | 定向測試 |
| B2-1 | 匯出含新節，24 列，欄位如定案；沒有快照紀錄的小時寫 `recorded: false`，不寫成 0 | `RunExportServiceTests` |
| B2-2 | PRTG 未啟用時這一節 `attached` 為 false | 單元測試 |
| B2-3 | 去識別化掃描對新節無命中，`guide` 新段落存在 | `RunExportDeidentifierTests` |
| B2-4 | WEB-SPEC 診斷匯出段落同步（`schemaVersion`、新節名稱） | `DocNarrativeGuardTests`＋人工對照 |

## 6. 批次 C：狀態變更「連續 0 筆」誤報

### 定案（待使用者確認）

- 狀態變更這一類不參與「曾有資料、連續 3 次 0 筆」的可疑判定；最近筆數照樣記、照樣在維護頁顯示。
- 理由：狀態變更沒有新列是正常情況（P9）；漏抓的防線是依現況對帳與未收斂即失敗（P10），新增筆數不是有效訊號。
- 不選「改記讀取筆數」：取數起點接續上次的位置，平穩時讀取筆數也是 0，誤報照舊。
- 其他類別（裝置、感測器、快照、數值）的計數是鏡像或取樣筆數，平常不會是 0，維持原判定。

### 改動

- C1：可疑判定的唯一入口（`PrtgFreshnessStore.IsSuspicious`，呼叫端 `PrtgProbeDtos.cs:171`）改為依類別判定，狀態變更恆為不可疑。健康告示（`HealthService.cs:258-262`）、維護頁（`prtg-admin.js:1228`）、設定頁（`settings.js:1098`）都經同一個 `Suspicious` 欄位，不需各自改。
- 既有資料：blob 內狀態變更的 `ZeroStreak` 不清除，只是不再判可疑；升級後健康頁的這一項立即消失。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| C1-1 | 狀態變更曾有資料、連續 5 次 0 筆 → 不可疑 | `PrtgFreshnessTests` |
| C1-2 | 裝置類同樣條件 → 仍可疑（反例） | `PrtgFreshnessTests`；突變：改成全部類別都排除 → 紅 |
| C1-3 | 健康告示的原因清單沒有狀態變更那一則 | `HealthAttentionTests` |
| C1-4 | PRTG-SPEC 描述新鮮度可疑判定的段落同步（目前沒寫，補一句） | 人工對照 |

## 7. 待決事項

| # | 問題 | 建議 | 理由 |
|---|---|---|---|
| D1 | A2「連線建立逾時同輪換新 client 重試一次」要不要做？ | 做 | A1 已消除已知的觸發條件；A2 是防線，換了網路環境也不會白白丟一輪。只對連線建立逾時（請求沒到 PRTG），不增加 PRTG 的查詢負擔 |
| D2 | 13:46 那種等候回應逾時要不要處理？ | 不處理，觀察 | 一天 1 次，不足以構成取樣不足；B1 上線後會以 `prtg-response-timeout` 出現在診斷，次數多了再看 |
| D3 | B2 診斷匯出要不要帶快照每小時診斷？ | 帶 | 這一輪的原因就是因為匯出看不到快照才要另外翻 `error.log`；只有計數與原因碼，沒有去識別化負擔 |
| D4 | 部署說明要不要補沒有 git 時的版本識別？ | 補，只改文件 | 測試主機從 `C:\Temp\LogForesight` 建置（堆疊路徑），健康頁顯示「建置時未取得版本識別」。實測（macOS、.NET 10 SDK、不在 git 內的 console 專案）：不帶參數時 InformationalVersion 是 `1.0.86.0`，帶 `-p:SourceRevisionId=abc1234def` 時是 `1.0.86.0+abc1234def`，`BuildVersion` 已能解析。Windows 測試主機未實測 |

## 8. 明確不做（本輪定案）

- **憑證指紋、主機群組、派工池**：站台設定，由使用者在測試主機處理（PRTG 維護的擷取參數、NetIQ 維護的連線參數填 SHA-256 指紋；「群組與授權」建群組並啟用派工池）。
- **「讀取 Security 記錄檔被拒」**（每天 1 筆 Warn）：執行站台的服務帳號要加入本機「Event Log Readers」群組，屬主機設定。
- **AI 空回覆**（23 筆詳細診斷全部重試後成功）：機制已處理，不動。
- **Sentinel 的連線建立逾時**（匯出 S003，12-10～12-14，1.0.82.2）：版本已舊、12-14 之後沒再出現；Sentinel client 都是每次作業建立（`NetiqPipelineService.cs:166`、`SentinelEventFetchService.cs:114`、`NetiqDirectoryClient.cs:342`），沒有跨作業重用，與本輪機制不同。B 上線後若再出現另案處理。
- **`AllowTlsResume = false`**：見第 4 節定案，列為 A 上線後仍失敗時的下一步實驗。

## 9. 上線與實機驗收

1. 部署到測試主機（建置時帶 `-p:SourceRevisionId`，健康頁版本列應顯示短 sha）。
2. 24 小時後檢查：
   - `logs/error.log` 沒有「PRTG 快照執行失敗」的連線建立逾時。
   - 健康頁沒有「PRTG 即時快照異常：取樣不足」。
   - 診斷匯出的快照每小時診斷（B2）：`prtg-connect-timeout` 為 0；`prtg-connect-retried` 的次數記下來。
3. 如果換新 client 後**仍有**連線建立逾時：2b 的推論不成立，問題在 PRTG 端或中間的網路設備。下一步在測試主機抓一次失敗時段的封包（看伺服器有沒有回 ServerHello），再決定是否試 `AllowTlsResume = false` 或調整 PRTG 端的 TLS 設定。

## 10. 收官

- 全量測試（Windows、macOS）並記錄與基線的差。
- 現行文件同步：PRTG-SPEC §3b（client 生命週期、失敗原因碼）、新鮮度可疑判定；WEB-SPEC 診斷匯出（B2）；README 部署（D1）。
- 本文件 `git mv` 進 `docs/archive/`，`docs/archive/README.md` 補索引。

## 11. 複檢紀錄

### 與既有設計的衝突

- A 推翻快照 client 重用（第 4 節「推翻的舊設計」已寫明理由與要改的測試）。
- A2 的重試與既有退避：重試在同一輪內、成功不算失敗，退避計數只看整輪結果，兩者不衝突；A2-4 驗證重試仍失敗時只算 1 次。
- B1 的新原因碼進 `ReasonCodes` 後，`IsLowSampling` 只看輪數不看原因碼，取樣不足的計數不受影響；B1-5 驗證重試成功不被算成不足。
- C 只改可疑判定，不改 `Record`，其他類別的計數與畫面不受影響。

### 四個常見漏洞

- 計數：B1 的原因碼一輪記一次；部分失敗的批數另算在既有的嘗試／成功批數。B2 沒有紀錄的小時寫 `recorded: false`，不與 0 混淆。
- 破壞性判準：本輪沒有刪除或覆蓋資料。
- 單向閘門：沒有。
- 移除：`PrtgClientSnapshot` 與快照用的 `SettingsBoundClient` 欄位移除時，grep 測試專案的反射呼叫（`InvokeGetClient`）一併遷移。

複檢完成，無新增事項。

## 12. 執行紀錄

| 作業-階段 | 執行者 | 結果 | 驗收 | 落差與處置 |
|---|---|---|---|---|
| 0 | 主代理 | 本文件、版號 1.0.86.0 | `VersionRoundGuardTests` | — |
