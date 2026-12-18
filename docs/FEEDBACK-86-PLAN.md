# FEEDBACK 第 86 輪規劃：PRTG 快照連線建立逾時、快照失敗原因看不到、狀態變更「連續 0 筆」誤報

> 狀態：規劃中（第 2 版：重新評估後改寫，待使用者決定第 9 節待決事項）
> 基準：dev@4c7ef8c5（1.0.85.5；測試基線 Windows 13,571 通過／17 略過、macOS 13,556 通過／32 略過）
> 來源：使用者於 2026-12-18 提供測試主機的系統健康畫面、排程作業頁診斷匯出（1.0.85.4，期間 12-05～12-18）與 `logs/error.log`（12-18 00:32～15:46）。
> 分支：`feature/feedback-86`（自 dev 開出）。

## 1. 目的

系統健康頁列出 5 項「需要注意」。逐項對照資料與程式後，2 項是程式問題，3 項是站台設定還沒做：

| 健康頁項目 | 判定 | 本輪處理 |
|---|---|---|
| PRTG 即時快照取樣不足（17 個小時） | 程式問題：快照查詢約一半在「建立連線」階段逾時，失敗後沒有在同一輪補救；失敗原因也沒進診斷 | 批次 A、B，查證 P |
| PRTG 擷取可疑：狀態變更連續 4 次 0 筆 | 程式問題：計的是「新增」筆數，狀態平穩的日子本來就是 0 | 批次 C |
| PRTG、Sentinel 開了「忽略憑證錯誤」且沒填指紋 | 站台設定，判定正確 | 不改程式（第 10 節） |
| 13 台啟用主機沒有加入主機群組 | 站台設定，判定正確 | 不改程式（第 10 節） |
| 沒有啟用中的派工池群組 | 站台設定，判定正確 | 不改程式（第 10 節） |

### 完成的定義

1. 快照查詢在「建立連線」階段逾時時，同一輪內以新的 client 重試一次；重試成功的那一輪算成功。
2. 快照不再有跨作業存活的 PRTG client。
3. 每小時診斷記下失敗類別、建立連線失敗時 client 是新建還是沿用、重試結果；健康頁「最常見原因」顯示真正的失敗類別，診斷匯出看得到這些數字。
4. 狀態變更不再因為「沒有新的狀態變化」被判成擷取可疑。
5. 各批驗收表逐列通過；兩個平台全量測試綠。
6. 實機驗收（第 11 節）：部署到測試主機 24 小時後，健康頁沒有取樣不足；診斷匯出看得出建立連線逾時是否仍發生、發生在新建還是沿用的 client，第 2e 節的假說至少能排除一個。

## 2. 核對結果

### 2a. 記錄檔統計（`error.log`，12-18 00:32～15:46）

- `PrtgSnapshotHostedService` 共 27 筆 ERROR：26 筆是**建立連線逾時**，1 筆（13:46）是**等候回應逾時**。
- 26 筆建立連線逾時的例外鏈都一樣：`TaskCanceledException` → `TimeoutException: A connection could not be established within the configured ConnectTimeout`。`ConnectTimeout` 是 10 秒（`OutboundHttp.cs:13`），涵蓋 TCP 連線與 TLS 握手兩段。
- 13:46 那筆的例外鏈是 `IOException`（`SocketException 995`）在 `HttpConnection.InitialFillAsync`：連線已建立、請求已送出，等回應時超過 PRTG 逾時設定，被期限權杖取消（`PrtgClient.cs:521`）。PRTG 偶爾回得慢，與上面那 26 筆不同類。
- 除 13:46 那筆是「第 2 次連續失敗」外，其餘每筆都是「第 1 次連續失敗」。

### 2b. 堆疊透露的時序

- 逾時例外由 `HttpConnectionPool.CreateConnectTimeoutException` 建立，它以 `ExceptionDispatchInfo.SetCurrentStackTrace` 記下**建立當下的呼叫堆疊**（dotnet/runtime `HttpConnectionPool.cs`，main 分支）。
- 記錄檔裡這段堆疊的最底層是 socket 的 I/O 完成回呼（`SocketAsyncEventArgs` 完成 → `SslStream.EnsureFullTlsFrameAsync` → `ReceiveHandshakeFrameAsync` → `ForceAuthenticationAsync` 完成 → `EstablishSslConnectionAsync` 擲出），不是計時器回呼。
- `EstablishSslConnectionAsync` 在握手完成後還會檢查一次權杖，已取消就丟掉剛建好的連線並擲出取消（同檔「Handle race condition if cancellation happens after SSL auth completes」區塊）。
- 判讀：**TLS 握手其實完成了，但花了超過 10 秒**；完成時連線逾時已經觸發，剛建好的連線被丟掉。不是伺服器完全不回應。
- 限制：靜態原始碼無法證明先後順序，這是依堆疊形狀的判讀（可信度高、未證實）。握手的最後一段讀取完成後，憑證驗證（`CompleteHandshake` → 建立憑證鏈）在同一條執行緒上同步執行，所以那 10 秒以上可能花在**等伺服器回應**，也可能花在**本機建立憑證鏈**，堆疊分不出來。

### 2c. 失敗時間點的間隔

快照每 60 秒醒來一次，距上次嘗試滿 15 分鐘才跑一輪（`PrtgSnapshotHostedService.cs:568`），實際輪距約 15 分 14 秒。02:19～15:46 之間 25 個失敗間隔的分布：

| 間隔 | 次數 | 代表的輪序 |
|---|---|---|
| 約 30 分 28 秒（2 輪） | 20 | 失敗 → 成功 → 失敗 |
| 約 45 分 44 秒（3 輪） | 4（06:07、07:23、08:09、13:30） | 失敗 → 成功 → 成功 → 失敗 |
| 16 分（1 輪） | 1（13:30 → 13:46） | 建立連線逾時之後，緊接著一次等候回應逾時 |

- 建立連線逾時**從來沒有連續發生兩輪**。如果各輪獨立、失敗率約 46%，25 個間隔裡預期會出現十次左右，實際是 0 次。
- 所以失敗**一定與前一輪的結果有關**，但從這份資料**分不出是哪一種關聯**：
  - 程式面：整輪失敗後會換新的 client（`RecordFailure` → `DisposeClient()`），所以「失敗的下一輪」永遠是新 client。
  - 時間面：「失敗的下一輪」也永遠是「上一次握手變慢之後 15 分鐘」。如果變慢的原因會被暫時記住（例如本機對某個網址的連線失敗會快取一段時間），也會得到同樣的形狀。
- 前一版規劃寫「換新的 client 一次都沒有建立連線逾時，所以是重用造成」，這是把兩種關聯混在一起了，見 2e。

### 2d. 程式碼核對

| # | 主張 | 判定 | 證據 |
|---|---|---|---|
| P1 | 快照服務跨輪重用同一個 PRTG client | ✅ | `PrtgSnapshotHostedService.cs:1820-1843` `GetClient` 經 `SettingsBoundClient`，設定指紋不變就回同一個實例；註解寫明重用目的是避免「連線池與 TLS 握手每輪重來」。測試 `PrtgSnapshotHostedServiceTests.cs:3161` 守著這個行為 |
| P2 | 整輪失敗後丟掉 client，下一輪換新 | ✅ | `RecordFailure`（`:1777-1795`）第一行 `DisposeClient()`；部分批次失敗不走這裡（`:800-803` 只寫 Warn） |
| P3 | 重用的 client 隔 15 分鐘後必須開新連線 | ✅ | `OutboundHttp.CreateHandler`（`OutboundHttp.cs:15-27`）只設 `PooledConnectionLifetime` 5 分鐘（`PrtgClient.cs:179`），閒置逾時用 .NET 預設 1 分鐘；堆疊也顯示是新建連線（`InjectNewHttp11ConnectionAsync`） |
| P4 | 全站只有快照服務跨作業重用 PRTG client | ✅ | 缺口補抓（`PrtgValueGapFillHostedService.cs:341`）、每日管線（`PrtgDailyPipeline.cs:136,162`）、結構同步、回填、探測、資源守門、範圍估算都是用完即丟；Sentinel 各路徑也是每次建立（`NetiqPipelineService.cs:166`、`SentinelEventFetchService.cs:114`、`NetiqDirectoryClient.cs:342`） |
| P5 | 這個環境每輪只有 1 批 | ✅ | 健康頁「每小時嘗試 4 批」對上每小時約 4 輪；目標數 ≤ 100（`PrtgSnapshotTargetResolver.BatchSize`）。每次失敗都是整輪失敗，例外進 `error.log` |
| P6 | 快照查詢沒有任何重試 | ✅ | `FetchFilteredAsync`（`:768`）直接呼叫 `GetBoundedJsonAsync`；有重試的是 `PrtgTablePager`（`PrtgTablePager.cs:326`，逾時／傳輸失敗可重試），快照不經它 |
| P7 | 「建立連線逾時」與「等候回應逾時」目前分不開 | ✅ | `PrtgClient.ClassifyTransportFailure`（`:444`）：OCE 或 `TimeoutException` 一律歸 `Timeout`。`HttpClient.Timeout` 的逾時也是 OCE 包 `TimeoutException`，只看例外型別分不出兩者 |
| P8 | 健康頁顯示「部分批次查詢 PRTG 失敗」與事實不符 | ✅ | `PrtgSnapshotAlert.cs:53`：沒有原因碼、嘗試多於成功的小時一律記 `batch-failed`，標籤寫「部分」；這裡實際是整輪失敗。失敗路徑不寫原因碼（`PrtgSnapshotDiagnosticsStore.cs:25-75`，目前只有跳過與「沒能在採樣間隔內完成」會寫） |
| P9 | 失敗原因只在 `error.log`，診斷匯出看不到 | ✅ | 快照不屬於任何一趟執行，`RecordFailure` 的 `Log.Error` 不進訊號組；匯出的 `signalTotals.errorFatal` 為 0；`RunExportService` 沒有快照每小時診斷 |
| P10 | 這份資料沒有可用的對照組 | ✅ | 缺口補抓每次建新 client，但單次請求失敗**不寫記錄**（只有長時間暫停寫 Warn，`PrtgValueGapFillHostedService.cs:378`），所以 `error.log` 沒有它的失敗不代表它沒失敗；夜間取數每天只跑一次、都成功，樣本太少 |
| P11 | 信任指紋或忽略憑證錯誤時，憑證判定不看憑證鏈 | ✅ | `ServerCertificateTrust.Validate`（`ServerCertificateTrust.cs:51-77`）：有指紋只比指紋，忽略錯誤一律放行，只有兩者都沒設才看 `SslPolicyErrors`。但 .NET 在呼叫這個回呼之前仍會先建立憑證鏈，預設允許下載缺少的中繼憑證 |
| P12 | 狀態變更的新鮮度記的是「新增筆數」 | ✅ | `PrtgFetchService.cs:537` `stateChangesCount = rangeResult.TotalWritten`、`:550` 記進新鮮度；`:1345` 的輸出寫「新增 N 筆（其餘已存在）」 |
| P13 | 狀態平穩的日子新增筆數本來就是 0 | ✅ | 取數起點逐裝置接續上次的位置（`PrtgFetchService.cs:1168-1170` `PrtgStateCoverage.ResumeFrom`）；`PrtgFreshnessStore.IsSuspicious`（`PrtgFreshnessStore.cs:59`）曾有資料且連續 3 次 0 筆就判可疑 |
| P14 | 漏抓狀態變化另有防線 | ✅ | 同步後依 PRTG 現況對帳（`PrtgFetchService.cs:541` `ReconcileWithMirror`），未收斂時整段記失敗（`:542-546`） |

### 2e. 假說評估

| 假說 | 內容 | 能解釋 2c 嗎 | 與其他證據 | 換新 client 有效嗎 | 同輪重試有效嗎 |
|---|---|---|---|---|---|
| H1 沿用 client 的狀態 | 沿用的 client 開新連線時帶著某種舊狀態，讓握手變慢 | 能 | 減弱：.NET 在 Windows 的 TLS 認證控制代碼快取（`SslSessionsCache`）是整個行程共用的靜態字典，鍵不含 handler，新舊 client 理論上共用同一份連線階段資訊；想不出 handler 專屬、會讓握手變慢的狀態 | 有效 | 有效 |
| H2a 本機建立憑證鏈時連外逾時 | PRTG 憑證缺中繼憑證或帶有外部網址，Windows 建立憑證鏈時嘗試下載，在封閉網路等到逾時；失敗後暫時記住，一段時間內直接跳過 | 能（時間面關聯） | 與「Sentinel 12-10～12-14 也有同型的建立連線逾時」（匯出 S003）相容，Sentinel 每次都是新 client；憑證內容未查 | 無效 | 有效（緊接的重試落在「已記住失敗」的期間內） |
| H2b PRTG 端握手偶發變慢 | PRTG 網頁伺服器或中間設備偶爾在握手階段延遲 | 勉強：隨機延遲不會「永不連續兩輪」 | — | 無效 | 可能有效 |

結論：

- **根本機制目前不明**。H1 與 H2a 都能解釋失敗的形狀，手上的資料分不出來；H2b 解釋力最弱。
- 前一版把「換新的 client」當主修法，只在 H1 成立時有效。本版改以**同一輪內換新 client 重試**為主修法，三個假說下都有效或可能有效。
- 「每次作業換新 client」仍然做：成本很小，上線後如果建立連線逾時還在，就排除了 H1。它同時是一個實驗。
- 針對 H2a 的低風險修法：信任指紋或忽略憑證錯誤時，憑證鏈的結果根本不會被使用（P11），可以關掉建立憑證鏈時的憑證下載（A3）。
- 另請使用者在測試主機做幾項查證（批次 P），可以直接確認或排除 H2a。

### 2f. 前一輪口頭分析與前一版規劃的更正

| 前面說的 | 更正 |
|---|---|
| 「一輪成功、一輪失敗交替」 | 大多數是；有 4 次是連續兩輪成功才失敗（2c） |
| 「TCP 已連上，卡在 TLS 握手，10 秒內沒收到伺服器的握手回應」 | 握手其實完成了，只是超過 10 秒；那段時間可能是在等伺服器，也可能是本機在建立憑證鏈（2b） |
| 「換新的 client 一次都沒有逾時，所以是重用造成」 | 混淆了兩種關聯：失敗後的下一輪同時是「新 client」也是「失敗後 15 分鐘」（2c、2e） |
| 「推測是 Windows TLS 依 handler 沿用連線階段」 | 證據不足，而且被 .NET 的行程共用快取削弱（2e 的 H1） |
| 「單批失敗的錯誤原文從來沒寫進記錄」 | 只對「一輪多批、部分失敗」成立；這個環境的失敗都是整輪，原文有進 `error.log`。缺口是失敗類別沒進診斷、健康頁與匯出（P8、P9） |
| 「補抓服務沒有錯誤，可當對照」 | 補抓的單次失敗不寫記錄，不能當對照（P10） |
| 「一天 23 次失敗」 | 26 次建立連線逾時，加上 1 次等候回應逾時 |

## 3. 批次總覽

| 批次 | 內容 | 規模 | 相依 |
|---|---|---|---|
| P | 前置查證：使用者在測試主機執行，不改程式 | 小 | 無 |
| A | 建立連線逾時的分類與同輪重試（主修法）、client 改為每次作業建立、信任指紋或忽略錯誤時不下載憑證 | 中 | A3 看 D2 |
| B | 失敗類別、client 新舊、重試結果寫進每小時診斷；健康頁、維護頁與診斷匯出顯示 | 中 | A1（要用到分類） |
| C | 狀態變更不參與「連續 0 筆」可疑判定 | 小 | 無 |
| D | 部署說明補「沒有 git 的建置怎麼帶版本識別」 | 小 | 無 |

順序：P（送出查證，等結果時不停工）→ A → B → C → D → 收官。A 是主修；B 讓實機驗收看得到結果，必須與 A 同一次上線；C、D 彼此獨立。

### 階段與實作方式

一個階段是一次可獨立驗收、獨立 commit 的變更，實作與測試同一階段；每段驗收通過就 commit 並 push。同一個 checkout 一次只有一個實作代理。

| 階段 | 內容 | 實作 | 驗收 |
|---|---|---|---|
| 0 | 開輪：本文件、版號 1.0.86.0 | 主代理 | `VersionRoundGuardTests`（已完成） |
| A1 | 建立連線逾時的分類；快照同輪換新 client 重試一次；重試成功的記錄等級 | 主代理先寫會紅的測試；Sonnet 5.5 subagent 實作 | A1-1～A1-9 |
| A2 | client 生命週期改為每次作業 | 同上 | A2-1～A2-6 |
| A3 | 信任指紋或忽略錯誤時關閉憑證下載（依 D2） | 主代理 | A3-1～A3-4 |
| B1 | 每小時診斷新增失敗類別與重試計數；健康頁與維護頁標籤 | Sonnet 5.5 subagent | B1-1～B1-8 |
| B2 | 排程作業頁診斷匯出帶快照每小時診斷 | Sonnet 5.5 subagent | B2-1～B2-4 |
| C1 | 狀態變更排除「連續 0 筆」判定 | Haiku 5.5 subagent | C1-1～C1-4 |
| D1 | 部署說明 | 主代理 | D1-1 |

## 4. 批次 P：前置查證（使用者執行，不改程式）

目的是確認或排除 H2a。都在測試主機上做，結果不影響 A1、A2、B、C 的實作，只影響 A3 與第 11 節的判讀。

| # | 查什麼 | 怎麼查 | 判讀 |
|---|---|---|---|
| P-1 | PRTG 的伺服器憑證是誰簽發的、有沒有外部網址 | 在測試主機用瀏覽器開 PRTG 網址，看憑證的「簽發者」，以及「授權資訊存取」與「CRL 發佈點」兩個欄位 | 自簽、且兩個欄位都沒有 → H2a 可能性低；由內部 CA 簽發且帶網址 → H2a 可能性高 |
| P-2 | 測試主機能不能連到 P-1 那些網址 | 在測試主機用瀏覽器或 PowerShell `Invoke-WebRequest` 開那些網址 | 連不到、而且要等十幾秒才失敗 → 支持 H2a |
| P-3 | Windows 建立憑證鏈時有沒有逾時 | 事件檢視器 → 應用程式及服務記錄檔 → Microsoft → Windows → CAPI2 → Operational，按右鍵「啟用記錄」，等過幾個失敗時段，看有沒有網址擷取逾時的事件 | 失敗時段有 → 證實 H2a |
| P-4 | Sentinel 在 12-10～12-14 的建立連線逾時（匯出 S003）時段 | 翻那幾天的 `error.log` | 若與 PRTG 快照失敗同時段，偏向本機的共同原因 |

## 5. 批次 A：建立連線逾時的處理與 client 生命週期

### 定案（待使用者確認）

- **主修法是同輪重試**（A1）：同一批查詢在「建立連線逾時」時，丟掉目前的 client、建立新的 client，同一批重試一次；重試成功，該批算成功。
  - 只重試建立連線逾時：請求還沒送到 PRTG，重試不會造成重複查詢或加重 PRTG 負擔。等候回應逾時、HTTP 狀態、格式不符、憑證失敗、401／403 都不重試（PRTG 慢或拒絕時重試只會更糟）。
  - 每批最多重試 1 次；重試仍是建立連線逾時，該批失敗，照現行流程進退避。
  - 重試要經 `PrtgRequestBudget` 與該輪期限，不另開配額。
- **client 存活範圍＝一次作業**（A2）：一次作業是一次 `WithOperationScopeAsync`（`PrtgSnapshotHostedService.cs:577` 的一輪快照，以及 `:441-466` 的輪外範圍工作）。作業內的快照查詢、範圍補抓、狀態補抓佇列共用同一個 client（維持 `PrtgSnapshotHostedServiceTests.cs:3134` 的行為）；作業結束（成功、失敗、取消、例外）就釋放。
  - 成本：每 15 分鐘多一次完整 TCP＋TLS 握手。15 分鐘輪距下，重用本來就拿不到池內連線（P3）。
  - 使用帳號密碼認證時，新 client 要先取一次 passhash，每輪多 1 個請求；可接受。
- **建立連線逾時與等候回應逾時分開**（A1）：不比對訊息字串（專案規則）。暫定判準：`SendAsync` 擲出 `OperationCanceledException`、呼叫端權杖沒有取消、期限權杖沒有取消，而且從送出起算的經過時間小於 `HttpClient.Timeout`。實作端要先以替身，以及真實 `SocketsHttpHandler` 連到不回應的本機埠，各實測一次兩側，結果寫進執行紀錄；判準不成立時停下回報。
- **記錄等級**（A1）：重試後成功只寫一行 Warn，不附堆疊；整輪失敗維持現行 `Log.Error` 附堆疊。站台自己補救成功的事不該以錯誤呈現。
- **A3（待決 D2）**：伺服器憑證採信任指紋或忽略錯誤時，連線處理常式關掉建立憑證鏈時的憑證下載（`SslClientAuthenticationOptions.CertificateChainPolicy` 的 `DisableCertificateDownloads`）；兩者都沒設（照系統預設驗證）時維持現狀，因為缺中繼憑證時可能需要下載。這一處在 `OutboundHttp`，PRTG 與 Sentinel 一起生效；AI 不傳憑證判定，不受影響。
  - 實測（macOS、.NET 10 SDK）：`SocketsHttpHandler.SslOptions.CertificateChainPolicy` 預設是 null（由 .NET 用預設原則，允許下載），設成 `DisableCertificateDownloads = true` 可編譯並讀回 true。「關掉後 Windows 建立憑證鏈時確實不連外」未實測，由第 11 節的實機結果判讀。

### 推翻的舊設計

- `GetClient` 註解「每輪都建新的會讓連線池與 TLS 握手每輪重來」與測試 `設定指紋不變時重用同一個client_指紋改變才換新並釋放舊的`（`PrtgSnapshotHostedServiceTests.cs:3161`）。本輪改為「跨作業不重用」，該測試改寫成新契約。理由：重用在 15 分鐘輪距下省不到東西（P3），而且它是唯一能用程式排除的假說（2e）。
- 設定指紋比對（`PrtgClientSnapshot`）在新契約下不再需要；`SettingsBoundClient` 仍由 AI、AD 使用，不動。測試裡的反射呼叫 `InvokeGetClient` 一併遷移。
- 快照「單批失敗只記數」（PRTG-SPEC §3b 第 165 行）改為「建立連線逾時先換新 client 重試一次，其餘失敗只記數」。

### 改動

- A1：`PrtgClient` 的傳輸失敗分出「建立連線逾時」（`PrtgFailureKind` 新增一個值，或另一個欄位，實作端決定）；快照的批次查詢遇到它時換新 client 重試一次；重試成功記 Warn。
- A2：快照服務在每次作業開始時建立 client、結束時釋放；`CurrentClient` 只在作業期間有值。`RecordFailure` 不再負責釋放。站台關閉（`StopAsync`、`Dispose`）時若有作業中的 client 也釋放。
- A3：`OutboundHttp.CreateHandler` 依呼叫端傳入的信任方式設定憑證下載；`PrtgClient`、`SentinelClient` 傳入信任方式。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| A1-1 | 替身 handler 模擬「第一次建立連線逾時、第二次成功」：該輪成功，`ConsecutiveFailures` 為 0，嘗試批數 1、成功批數 1 | 單元測試；突變：拿掉重試 → 紅 |
| A1-2 | 重試用的是新的 client（與第一次不是同一實例），舊的已釋放 | 單元測試 |
| A1-3 | 等候回應逾時、HTTP 500、格式不符、401：都不重試（只送 1 個請求） | 單元測試，每類一例 |
| A1-4 | 建立連線逾時重試後仍逾時：該輪失敗，只算 1 次連續失敗，只送 2 個請求 | 單元測試；邊界：不會重試第 2 次 |
| A1-5 | 分類兩側：建立連線逾時 → 建立連線類；期限權杖到期 → 等候回應類；呼叫端取消 → 往外擲取消，不算失敗 | `PrtgClientTests`；突變：拿掉判準的「期限權杖沒取消」→ 紅 |
| A1-6 | 以真實 `SocketsHttpHandler` 連本機一個只接受 TCP、不回 TLS 的埠，分類為建立連線類；連會延遲回應的本機伺服器，分類為等候回應類 | 整合測試（本機監聽，用 `Close` 不用 `Stop`） |
| A1-7 | 重試成功只寫一行 Warn、不寫 Error；整輪失敗仍寫 Error | 單元測試（收集記錄） |
| A1-8 | 一輪 2 批、只有 1 批建立連線逾時：只有那 1 批重試，另一批不受影響 | 單元測試 |
| A1-9 | 守門：`UserFacingMessageGuardTests`、`PrtgFailureTextTests`、建置（`BannedSymbols`） | 定向測試 |
| A2-1 | 連續兩輪快照建立兩個不同的 client；第一輪結束後，第一個 client 送請求擲 `ObjectDisposedException`（經 `PrtgClientException` 包裝） | 單元測試；突變：拿掉作業結束的釋放 → 紅 |
| A2-2 | 同一輪內快照查詢、範圍補抓、狀態補抓佇列用同一個 client 實例 | 單元測試 |
| A2-3 | 輪外範圍工作結束後 client 已釋放 | 單元測試 |
| A2-4 | 作業中途擲例外或取消，client 仍被釋放 | 單元測試（兩種各一例） |
| A2-5 | 站台關閉時沒有遺留未釋放的 client | 單元測試 |
| A2-6 | `PrtgSnapshotHostedServiceTests` 全綠；改寫的只有 `:3161` 一個測試，其他既有斷言與新契約衝突時停下回報，不改斷言 | 定向測試 |
| A3-1 | 信任指紋：handler 的憑證鏈原則關閉下載 | 單元測試 |
| A3-2 | 忽略錯誤：同上 | 單元測試 |
| A3-3 | 兩者都沒設：維持預設（允許下載） | 單元測試；突變：一律關閉 → 紅 |
| A3-4 | Sentinel 走同一出口，三種情況同上 | 單元測試 |

## 6. 批次 B：快照失敗原因看得到

### 定案（待使用者確認）

- 每輪快照失敗（整輪或部分批次）時，依 A1 的分類把原因碼寫進該小時診斷的 `ReasonCodes`。原因碼（暫定）：`prtg-connect-timeout`、`prtg-response-timeout`、`prtg-http-status`、`prtg-contract`、`prtg-credential`、`prtg-transport`。
- 建立連線逾時另記 client 新舊：`prtg-connect-timeout-fresh`（新建的 client）與 `prtg-connect-timeout-reused`（沿用的 client；A2 後只剩同一作業內第二個以後的請求）。這兩個計數用來在上線後區分 H1 與 H2a（第 11 節）。
- 重試結果：`prtg-connect-retried-ok`、`prtg-connect-retried-failed`。重試成功不算失敗、不影響取樣不足的計數。
- `PrtgSnapshotAlert.ReasonLabel` 補這些代碼的白話標籤；`batch-failed` 的標籤改成「查詢 PRTG 失敗（原因未分類）」，不再寫「部分」。
- 部分批次失敗的 Warn 行補上失敗類別（目前只寫「N 批查詢失敗」）。

### 改動

- B1：`PrtgSnapshotDiagnosticsStore.Record` 新增失敗結果的記法（新的 outcome 或沿用既有 outcome 加原因碼，實作端決定）；`MostCommonReason` 自然取到新原因碼。健康頁快照卡、PRTG 維護頁鏡像狀態沿用 `LowSamplingText`，文字跟著變，不改版面。
- B2：排程作業頁的診斷匯出新增一節「快照每小時診斷」，近 24 個完整小時，每小時列出：嘗試批數、成功批數、原因碼與次數、是否預期暫停。`meta.schemaVersion` 加 1；`guide` 補一段說明。只有計數與固定原因碼，不含感測器或主機。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| B1-1 | 整輪建立連線逾時（新 client）→ 該小時 `prtg-connect-timeout`、`prtg-connect-timeout-fresh` 各為 1 | 單元測試 |
| B1-2 | 一輪 2 批、1 批 HTTP 500 → `prtg-http-status` 為 1，成功批數 1 | 單元測試 |
| B1-3 | 6 個取樣不足的小時都是建立連線逾時 → `LowSamplingText` 的最常見原因是建立連線逾時的白話標籤 | `PrtgSnapshotAlertTests` |
| B1-4 | 沒有原因碼、嘗試多於成功的小時 → 標籤是「查詢 PRTG 失敗（原因未分類）」；全專案不再出現「部分批次查詢 PRTG 失敗」 | 單元測試＋`git grep` 零命中（先以舊字串試跑，確認判準會命中） |
| B1-5 | 重試成功 → `prtg-connect-retried-ok` 為 1，該小時不因此算取樣不足 | 單元測試；邊界：成功輪數剛好 75% 的小時不算不足、少一輪就算 |
| B1-6 | 原因碼長度在 `MaximumReasonCharacters` 內；舊格式的診斷 blob 讀得進來 | 單元測試 |
| B1-7 | 失敗原因碼與跳過原因碼同時存在時，`MostCommonReason` 取次數多的，同數時順序固定 | 單元測試 |
| B1-8 | 守門：`HealthAttentionGuardTests`、`HealthPrtgSnapshotTests`、`PrtgSnapshotDiagnosticsTests`、`PrtgSnapshotDiagnosticsApiTests` | 定向測試 |
| B2-1 | 匯出含新節，24 列，欄位如定案；沒有快照紀錄的小時寫 `recorded: false`，不寫成 0 | `RunExportServiceTests` |
| B2-2 | PRTG 未啟用時這一節 `attached` 為 false | 單元測試 |
| B2-3 | 去識別化掃描對新節無命中，`guide` 新段落存在 | `RunExportDeidentifierTests` |
| B2-4 | WEB-SPEC 診斷匯出段落同步（`schemaVersion`、新節名稱） | `DocNarrativeGuardTests`＋人工對照 |

## 7. 批次 C：狀態變更「連續 0 筆」誤報

### 定案（待使用者確認）

- 狀態變更這一類不參與「曾有資料、連續 3 次 0 筆」的可疑判定；最近筆數照樣記、照樣在維護頁顯示。
- 理由：狀態變更沒有新列是正常情況（P13）；漏抓的防線是依現況對帳與未收斂即失敗（P14）。
- 評估過但不選的做法：
  - 改記讀取筆數：取數起點接續上次的位置，平穩時讀取筆數也是 0，誤報照舊。
  - 改記查詢的裝置數：0 只代表取數範圍是空的，這已由範圍與對應的檢查涵蓋，重複告警。
  - 提高連續次數門檻：只是延後誤報，平穩一週還是會出現。
- 其他類別（裝置、感測器、快照、數值）的計數是鏡像或取樣筆數，平常不會是 0，維持原判定。

### 改動

- C1：可疑判定的唯一入口 `PrtgFreshnessStore.IsSuspicious`（呼叫端 `PrtgProbeDtos.cs:171`）改為依類別判定，狀態變更恆為不可疑。健康告示（`HealthService.cs:258-262`）、維護頁、設定頁都經同一個 `Suspicious` 欄位，不需各自改。
- 既有資料：blob 內狀態變更的 `ZeroStreak` 不清除，只是不再判可疑；升級後健康頁的這一項立即消失。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| C1-1 | 狀態變更曾有資料、連續 5 次 0 筆 → 不可疑 | `PrtgFreshnessTests` |
| C1-2 | 裝置類同樣條件 → 仍可疑（反例） | `PrtgFreshnessTests`；突變：改成全部類別都排除 → 紅 |
| C1-3 | 健康告示的原因清單沒有狀態變更那一則 | `HealthAttentionTests` |
| C1-4 | PRTG-SPEC 描述新鮮度可疑判定的段落同步（目前沒寫，補一句） | 人工對照 |

## 8. 批次 D：部署時帶版本識別

- 測試主機從 `C:\Temp\LogForesight` 建置（堆疊路徑），沒有 git，健康頁顯示「建置時未取得版本識別」。
- 實測（macOS、.NET 10 SDK、不在 git 內的 console 專案）：不帶參數時 InformationalVersion 是 `1.0.86.0`；帶 `-p:SourceRevisionId=abc1234def` 時是 `1.0.86.0+abc1234def`。`BuildVersion` 已能解析。Windows 測試主機未實測。
- D1：README 部署段補「從壓縮檔建置時加 `-p:SourceRevisionId=<commit>`」。驗收 D1-1：`DocNarrativeGuardTests` 綠；實機部署後健康頁版本列有短 sha（第 11 節）。

## 9. 待決事項

| # | 問題 | 建議 | 理由 |
|---|---|---|---|
| D1 | 主修法用「同輪換新 client 重試一次」，而不是「只改成每次作業換新 client」？ | 兩者都做，以重試為主 | 根本機制未明（2e）；重試在三個假說下都有效或可能有效，換新 client 只在 H1 下有效，但成本小，而且能當實驗排除 H1 |
| D2 | A3「信任指紋或忽略錯誤時不下載憑證」要不要做？ | 做 | 這兩種模式本來就不看憑證鏈（P11），關掉下載沒有安全或功能上的損失；若 H2a 成立，它直接消除原因，PRTG 與 Sentinel 一起受益。若 P-1 查出憑證是自簽、沒有外部網址，A3 沒有作用但也無害 |
| D3 | 要不要把建立連線逾時從 10 秒調長？ | 不調 | 10 秒是全站對外連線的共同設定；調長只是把慢藏起來。先靠 B 的計數看實際發生頻率 |
| D4 | 13:46 那種等候回應逾時要不要處理？ | 不處理，觀察 | 一天 1 次，不足以構成取樣不足；B1 上線後會以 `prtg-response-timeout` 出現在診斷 |
| D5 | 重試成功只寫 Warn、整輪失敗維持 Error？ | 是 | 站台自己補救成功的事不該以錯誤呈現；整輪失敗仍要讓人看得到 |
| D6 | B2 診斷匯出要不要帶快照每小時診斷？ | 帶 | 這一輪就是因為匯出看不到快照，才要另外翻 `error.log`；只有計數與原因碼 |

## 10. 明確不做（本輪定案）

- **憑證指紋、主機群組、派工池**：站台設定，由使用者在測試主機處理（PRTG 維護的擷取參數、NetIQ 維護的連線參數填 SHA-256 指紋；「群組與授權」建群組並啟用派工池）。
- **「讀取 Security 記錄檔被拒」**（每天 1 筆 Warn）：執行站台的服務帳號要加入本機「Event Log Readers」群組，屬主機設定。
- **AI 空回覆**（23 筆詳細診斷全部重試後成功）：機制已處理，不動。
- **缺口補抓單次失敗不寫記錄**（P10）：它有自己的退避與暫停告示，本輪不加記錄；若第 11 節需要對照組再議。
- **調長建立連線逾時**：見 D3。

## 11. 上線與實機驗收

1. 部署到測試主機（建置時帶 `-p:SourceRevisionId`，健康頁版本列應顯示短 sha）。
2. 24 小時後檢查：
   - 健康頁沒有「PRTG 即時快照異常：取樣不足」。
   - 診斷匯出的快照每小時診斷：記下 `prtg-connect-timeout-fresh`、`prtg-connect-timeout-reused`、`prtg-connect-retried-ok`、`prtg-connect-retried-failed` 的次數。
3. 依結果判讀：

| 結果 | 判讀 | 下一步 |
|---|---|---|
| 建立連線逾時全部消失 | H1 或 H2a（A3 生效）其一成立；配合 P-1～P-3 的結果判斷是哪一個 | 結案 |
| 仍有建立連線逾時，發生在新建的 client，而且重試成功 | 排除 H1；是本機或 PRTG 端的原因，重試已補救 | 依 P 的結果決定是否處理本機憑證設定；程式不再改 |
| 仍有建立連線逾時，重試也失敗 | H2b 或其他未知原因 | 在失敗時段抓一次封包，看伺服器回應握手的時間 |

## 12. 收官

- 全量測試（Windows、macOS）並記錄與基線的差。
- 現行文件同步：PRTG-SPEC §3b（client 生命週期、建立連線逾時重試、失敗原因碼）、新鮮度可疑判定；WEB-SPEC 診斷匯出（B2）；README 部署（D1）；`OutboundHttp` 的憑證下載規則寫進對外連線相關段落。
- 本文件 `git mv` 進 `docs/archive/`，`docs/archive/README.md` 補索引。

## 13. 複檢紀錄

### 與既有設計的衝突

- A2 推翻快照 client 重用（第 5 節「推翻的舊設計」已寫明理由與要改的測試）。
- A1 的重試與既有退避：重試在同一輪內、成功不算失敗，退避只看整輪結果；A1-4 驗證重試仍失敗時只算 1 次。
- A1 的重試與請求配額：重試經同一個 `PrtgRequestBudget`，每批最多多 1 個請求；該輪期限不變。
- A3 改動 `OutboundHttp`，影響 PRTG 與 Sentinel 的所有連線（含探測、回填、夜間取數），只在信任指紋或忽略錯誤時生效；照系統預設驗證的站台行為不變（A3-3）。
- B1 的新原因碼進 `ReasonCodes` 後，`IsLowSampling` 只看輪數不看原因碼，取樣不足的計數不受影響；B1-5 驗證重試成功不被算成不足。
- C 只改可疑判定，不改 `Record`，其他類別的計數與畫面不受影響。

### 四個常見漏洞

- 什麼算一個：B1 的原因碼一批記一次；重試成功的那批只記 `prtg-connect-retried-ok`，不記 `prtg-connect-timeout`（避免同一批既算失敗又算成功）。B2 沒有紀錄的小時寫 `recorded: false`，不與 0 混淆。
- 破壞性判準：本輪沒有刪除或覆蓋資料。
- 單向閘門：沒有。
- 移除：`PrtgClientSnapshot` 與快照用的 `SettingsBoundClient` 欄位移除時，測試裡的反射呼叫（`InvokeGetClient`）一併遷移；舊字串「部分批次查詢 PRTG 失敗」以 `git grep` 零命中驗收。

### 本版的評估方式

- 重新檢視根因時，從四個角度各問一次：資料能不能分出假說（2c）、堆疊能告訴我們什麼（2b）、有沒有對照組（P10）、修法在每個假說下是否有效（2e）。
- 前一版的主修法只對一個假說有效；本版改成三個假說下都有效的修法，並把能排除假說的計數放進 B，讓上線結果可以判讀。

複檢完成，無新增事項。

## 14. 執行紀錄

| 作業-階段 | 執行者 | 結果 | 驗收 | 落差與處置 |
|---|---|---|---|---|
| 0 | 主代理 | 本文件初版、版號 1.0.86.0 | `VersionRoundGuardTests` | — |
| 0 | 主代理 | 本文件第 2 版：重新評估假說，主修法改為同輪重試，新增批次 P 與 A3 | `DocNarrativeGuardTests` | — |
