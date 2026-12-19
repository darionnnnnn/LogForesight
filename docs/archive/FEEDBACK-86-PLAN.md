# FEEDBACK 第 86 輪規劃：PRTG 快照連線建立逾時、快照失敗原因看不到、狀態變更「連續 0 筆」誤報

> 狀態：全案完成（2026-12-19 換模型體檢與終檢完成，併入 dev；第 3 版定案；2026-12-18 使用者指示開始實作，第 9 節 D1～D6 依建議定案）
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

本輪完工條件，全部可以在開發機自動驗收：

1. 快照查詢在「建立連線」階段逾時時，同一輪內以新的 client 重試一次；重試成功的那一輪算成功（A1）。
2. 快照不再有跨作業存活的 PRTG client（A2）。
3. 每小時診斷記下失敗原因碼與重試成功次數；健康頁「最常見原因」顯示真正的失敗類別，診斷匯出看得到這些數字（B）。
4. 狀態變更不再因為「沒有新的狀態變化」被判成擷取可疑（C）。
5. 第 5～8 節的驗收表逐列通過，每一列在執行紀錄記下測試名稱或指令輸出；兩個平台全量測試綠。

不是完工條件、但上線後要看的事，放在第 11 節：測試主機上取樣不足是否消失、建立連線逾時是否還發生。這些要在測試主機才看得到，開發機無法驗證。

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
| B | 失敗原因碼與重試成功次數寫進每小時診斷；健康頁、維護頁與診斷匯出顯示 | 中 | A1（要用到建立連線逾時的標示） |
| C | 狀態變更不參與「連續 0 筆」可疑判定 | 小 | 無 |
| D | 部署說明補「沒有 git 的建置怎麼帶版本識別」 | 小 | 無 |

順序：P（送出查證，等結果時不停工）→ A → B → C → D → 收官。A 是主修；B 讓實機驗收看得到結果，必須與 A 同一次上線；C、D 彼此獨立。

### 階段與實作方式

一個階段是一次可獨立驗收、獨立 commit 的變更，實作與測試同一階段；每段驗收通過就 commit 並 push。同一個 checkout 一次只有一個實作代理。

| 階段 | 內容 | 實作 | 驗收 |
|---|---|---|---|
| 0 | 開輪：本文件、版號 1.0.86.0 | 主代理 | `VersionRoundGuardTests`（已完成） |
| A1 | 建立連線逾時的標示與說明文字；快照同輪以新 client 重試一次；重試成功的記錄等級 | 主代理先寫會紅的測試；Sonnet 5.5 subagent 實作 | A1-1～A1-11 |
| A2 | client 生命週期改為每次作業 | 同上 | A2-1～A2-7 |
| A3 | 信任指紋或忽略錯誤時關閉憑證下載（依 D2） | 主代理 | A3-1～A3-4 |
| B1 | 每小時診斷新增失敗原因碼與重試成功計數；健康頁與維護頁標籤 | Sonnet 5.5 subagent | B1-1～B1-10 |
| B2 | 排程作業頁診斷匯出帶快照每小時診斷 | Sonnet 5.5 subagent | B2-1～B2-4 |
| C1 | 狀態變更排除「連續 0 筆」判定 | Haiku 5.5 subagent | C1-1～C1-4 |
| D1 | 部署說明 | 主代理 | D1-1、D1-2 |

## 4. 批次 P：前置查證（使用者執行，不改程式）

目的是確認或排除 H2a。都在測試主機上做，由使用者執行，不是本輪完工條件；結果不影響 A1、A2、B、C 的實作，只影響 A3 的效益與第 11 節的判讀。

| # | 查什麼 | 怎麼查 | 判讀 |
|---|---|---|---|
| P-1 | PRTG 的伺服器憑證是誰簽發的、有沒有外部網址 | 在測試主機用瀏覽器開 PRTG 網址，看憑證的「簽發者」，以及「授權資訊存取」與「CRL 發佈點」兩個欄位 | 自簽、且兩個欄位都沒有 → H2a 可能性低；由內部 CA 簽發且帶網址 → H2a 可能性高 |
| P-2 | 測試主機能不能連到 P-1 那些網址 | 在測試主機用瀏覽器或 PowerShell `Invoke-WebRequest` 開那些網址 | 連不到、而且要等十幾秒才失敗 → 支持 H2a |
| P-3 | Windows 建立憑證鏈時有沒有逾時 | 事件檢視器 → 應用程式及服務記錄檔 → Microsoft → Windows → CAPI2 → Operational，按右鍵「啟用記錄」，等過幾個失敗時段，看有沒有網址擷取逾時的事件 | 失敗時段有 → 證實 H2a |
| P-4 | Sentinel 在 12-10～12-14 的建立連線逾時（匯出 S003）時段 | 翻那幾天的 `error.log` | 若與 PRTG 快照失敗同時段，偏向本機的共同原因 |

## 5. 批次 A：建立連線逾時的處理與 client 生命週期

### 定案（待使用者確認）

- **主修法是同輪重試**（A1）：某一批查詢在「建立連線逾時」時，另建一個只給這次重試用的 client，同一批重試一次，用完就釋放；重試成功，該批算成功。
  - 不釋放該輪共用的 client：一輪最多 3 批並行、共用同一個 client（`FetchFilteredAsync` 的 `Parallel.ForEachAsync`），中途釋放會讓其他進行中的批次擲 `ObjectDisposedException`。
  - 重試用的 client 與原本同一個用途（`PrtgRequestPurpose.Snapshot`）、同一個 `PrtgRequestBudget`、同一個該輪期限權杖；該輪已取消或期限已到就不重試。
  - 只重試建立連線逾時：請求還沒送到 PRTG，重試不會造成重複查詢或加重 PRTG 負擔。等候回應逾時、HTTP 狀態、格式不符、憑證失敗、401／403 都不重試。
  - 每批最多重試 1 次；重試仍失敗（不論哪一類），該批失敗，照現行流程計數與退避。
- **建立連線逾時的標示方式**（A1）：`PrtgClientException` 新增一個布林屬性（暫名 `IsConnectPhase`），`Kind` 維持 `Timeout`。不新增 `PrtgFailureKind` 的值：既有的判斷（`PrtgTablePager.cs:326` 的可重試清單、`PrtgFailureText.ForTransport`、`PrtgFetchService.cs:1028,1702`）都以 `Kind` 分支，新增列舉值會讓分頁查詢不再重試這一類逾時。
- **判準**（A1，實作定案）：不比對訊息字串。處理常式是真實連線池（`SocketsHttpHandler`）、`SendAsync` 擲出 `OperationCanceledException`、呼叫端權杖沒有取消、期限權杖沒有取消，而且從送出起算的經過時間小於 `HttpClient.Timeout`（請求逾時不會提早觸發，剩下的取消來源只有連線逾時）。PRTG 逾時設定小於或等於連線逾時時兩者分不開，一律當成等候回應逾時（不重試）。
  - 實作時推翻了暫定的「經過時間至少等於連線逾時」下限：連線池讓請求與連線嘗試脫鉤，3 批並行時有一批收到別批先開始的連線嘗試的失敗，自己的經過時間短於連線逾時，被誤判成等候回應逾時而沒重試（A1-5 五次中兩次紅）。改以「真實連線池」排除替身。
- **給人看的文字**（A1）：建立連線逾時用自己的說明（暫定「與 PRTG 建立連線逾時：10 秒內沒有完成連線與加密交握。請確認網路與 PRTG 伺服器狀態。」），不再顯示「請確認 PRTG 伺服器負載與逾時設定」——那個逾時設定管不到這 10 秒。這段文字經 `PrtgFailureText`，測試連線、探測、回填的失敗訊息一起變正確。
- **記錄等級**（A1）：重試後成功只寫一行 Warn，不附堆疊；整輪失敗維持現行 `Log.Error` 附堆疊。
- **client 存活範圍＝一次作業**（A2）：一次作業是一次 `WithOperationScopeAsync`（`PrtgSnapshotHostedService.cs:577` 的一輪快照，以及 `:441-466` 的輪外範圍工作）。作業內三個取用點（`:752` 快照查詢、`:987` 範圍補抓、`:1141` 狀態補抓佇列）共用同一個 client（維持 `PrtgSnapshotHostedServiceTests.cs:3134` 的行為）；作業結束（成功、失敗、取消、例外）就釋放。
  - 成本：每 15 分鐘多一次完整 TCP＋TLS 握手；使用帳號密碼認證時每輪多 1 個取 passhash 的請求。15 分鐘輪距下重用本來就拿不到池內連線（P3）。
- **A3（待決 D2）**：伺服器憑證採信任指紋或忽略錯誤時，連線處理常式關掉建立憑證鏈時的憑證下載；兩者都沒設（照系統預設驗證）時維持現狀，因為缺中繼憑證時可能需要下載。
  - 「會不會用到憑證鏈」只由 `ServerCertificateTrust` 回答（新增一個唯讀屬性），`OutboundHttp.CreateHandler` 依它設定；`PrtgClient` 與 `SentinelClient` 不各自判斷。AI 不傳憑證判定，不受影響。
  - 憑證判定回呼照樣掛著：探測顯示伺服器出示的指紋、指紋不符時的拒絕訊息都不變。
  - 實測（macOS、.NET 10 SDK）：`SocketsHttpHandler.SslOptions.CertificateChainPolicy` 預設是 null（由 .NET 用預設原則，允許下載），設成 `DisableCertificateDownloads = true` 可編譯並讀回 true。「關掉後 Windows 建立憑證鏈時確實不連外」未實測，屬上線後觀察（第 11 節）。

### 推翻的舊設計

- `GetClient` 註解「每輪都建新的會讓連線池與 TLS 握手每輪重來」與測試 `設定指紋不變時重用同一個client_指紋改變才換新並釋放舊的`（`PrtgSnapshotHostedServiceTests.cs:3161`）。本輪改為「跨作業不重用」，該測試改寫成新契約。理由：重用在 15 分鐘輪距下省不到東西（P3），而且它是唯一能用程式排除的假說（2e）。
- 快照服務裡的設定指紋比對（`PrtgClientSnapshot` 與 `_clientBinding`）在新契約下沒有用途，一併移除；`SettingsBoundClient` 類別仍由 AI、AD 使用，不動。測試裡的反射呼叫 `InvokeGetClient` 一併遷移。
- 快照「單批失敗只記數」（PRTG-SPEC §3b 第 165 行）改為「建立連線逾時先以新的 client 重試一次，其餘失敗只記數」。

### 改動

- A1：`PrtgClient` 標示建立連線逾時並給專屬說明；快照批次查詢遇到它時以一次性的新 client 重試一次；重試成功記 Warn。
- A2：快照服務在每次作業開始時建立 client、結束時釋放；`CurrentClient` 只在作業期間有值。`RecordFailure` 不再負責釋放。站台關閉時若有作業中的 client 也釋放。
- A3：`ServerCertificateTrust` 新增「是否採用系統憑證鏈結果」的屬性；`OutboundHttp.CreateHandler` 依它設定憑證下載；`PrtgClient`、`SentinelClient` 把信任物件交給它。

### 測試／驗收

每段的定向篩選除了表中的測試類，固定加上 `FullyQualifiedName~Guard`（全專案掃描型守門）。

| # | 驗收 | 形式 |
|---|---|---|
| A1-1 | 替身模擬「第一次建立連線逾時、第二次成功」：該輪成功，`ConsecutiveFailures` 為 0，嘗試批數 1、成功批數 1，取得的感測器數與正常輪相同 | 單元測試；突變：拿掉重試 → 紅 |
| A1-2 | 重試用的是另一個 client 實例，重試結束後它已釋放；該輪共用的 client 在重試期間沒有被釋放 | 單元測試 |
| A1-3 | 等候回應逾時、HTTP 500、格式不符、401：都不重試（只送 1 個請求） | 單元測試，每類一例 |
| A1-4 | 建立連線逾時重試後仍逾時：該輪失敗，只算 1 次連續失敗，只送 2 個請求 | 單元測試；邊界：不會重試第 2 次 |
| A1-5 | 一輪 3 批並行、其中 1 批建立連線逾時：只有那 1 批重試，另外 2 批的結果完整，沒有 `ObjectDisposedException` | 單元測試；突變：重試時釋放共用 client → 紅 |
| A1-6 | 以真實 `SocketsHttpHandler`（`ConnectTimeout` 設為 300 毫秒、注入 `PrtgClient`）連本機一個只接受 TCP、不回應的埠：例外 `Kind` 為 `Timeout`、`IsConnectPhase` 為 true。連一個接受連線後延遲回應的本機 HTTP 伺服器並讓 PRTG 逾時先到：`IsConnectPhase` 為 false。呼叫端取消：往外擲取消 | `PrtgClientTests`（本機監聽用 `Close` 不用 `Stop`）；突變：拿掉判準的「期限權杖沒取消」→ 紅 |
| A1-7 | PRTG 逾時設定小於或等於建立連線逾時的情況：`IsConnectPhase` 為 false（不重試） | `PrtgClientTests` |
| A1-8 | 建立連線逾時的訊息是專屬說明，不含「逾時設定」；等候回應逾時的訊息不變 | `PrtgFailureTextTests`、`PrtgClientTests` |
| A1-9 | 分頁查詢對建立連線逾時仍會重試（`Kind` 沒變） | `PrtgTablePagerTests` 新增一例，既有案例全綠 |
| A1-10 | 重試成功只寫一行 Warn、不寫 Error；整輪失敗仍寫 Error | 單元測試（收集記錄） |
| A1-11 | 該輪期限已到或已取消時不重試 | 單元測試 |
| A2-1 | 連續兩輪快照建立兩個不同的 client；第一輪結束後，第一個 client 送請求擲 `ObjectDisposedException`（經 `PrtgClientException` 包裝） | 單元測試；突變：拿掉作業結束的釋放 → 紅 |
| A2-2 | 同一輪內快照查詢、範圍補抓、狀態補抓佇列用同一個 client 實例 | 單元測試 |
| A2-3 | 輪外範圍工作結束後 client 已釋放 | 單元測試 |
| A2-4 | 作業中途擲例外或取消，client 仍被釋放 | 單元測試（兩種各一例） |
| A2-5 | 站台關閉時沒有遺留未釋放的 client | 單元測試 |
| A2-6 | `PrtgSnapshotHostedServiceTests` 全綠；改寫的只有 `:3161` 一個測試，其他既有斷言與新契約衝突時停下回報，不改斷言 | 定向測試 |
| A2-7 | `git grep -n "PrtgClientSnapshot\|_clientBinding" LogForesight.Web LogForesight.Tests` 零命中（先在改動前確認判準會命中） | 指令 |
| A3-1 | 信任指紋、忽略錯誤兩種情況：handler 的憑證鏈原則關閉下載，憑證判定回呼仍掛著 | 新測試類 `OutboundHttpTests` |
| A3-2 | 兩者都沒設：憑證鏈原則維持預設（null） | 同上；突變：一律關閉 → 紅 |
| A3-3 | `PrtgClient` 與 `SentinelClient` 自建的 handler 都反映各自的信任設定（三種情況） | `PrtgClientTests`、`SentinelClientTests` |
| A3-4 | 注入 handler（測試用）時不受影響 | 既有測試全綠 |

## 6. 批次 B：快照失敗原因看得到

### 定案（待使用者確認）

- 每批快照查詢失敗時，把原因碼寫進該小時診斷的 `ReasonCodes`。原因碼由**一個對應函式**從例外的 `Kind` 與 `IsConnectPhase` 得出，不另立一套分類：

| 原因碼（暫定） | 來源 | 白話標籤（暫定） |
|---|---|---|
| `prtg-connect-timeout` | `Timeout` 且 `IsConnectPhase`（重試後仍失敗才記） | 與 PRTG 建立連線逾時 |
| `prtg-response-timeout` | `Timeout` | 等候 PRTG 回應逾時 |
| `prtg-transport` | `Transport` | 連不上 PRTG |
| `prtg-http-status` | `HttpStatus` | PRTG 回應錯誤狀態 |
| `prtg-credential` | `Credential` | PRTG 認證失敗 |
| `prtg-other` | 其他（含回應格式不符） | 查詢 PRTG 失敗（其他原因） |
| `prtg-connect-retried-ok` | 建立連線逾時、重試成功 | 不是失敗，不當成最常見原因的候選 |

- 一批記一次。重試成功的那批只記 `prtg-connect-retried-ok`，不記 `prtg-connect-timeout`。
- 不記「client 是新建還是沿用」：A2 上線後每輪第一個請求一定在新建的 client 上，這個欄位幾乎只有一個值；A2 本身就是排除 H1 的實驗（第 11 節）。
- `PrtgSnapshotAlert.ReasonLabel` 補上表的標籤；`batch-failed` 的標籤改成「查詢 PRTG 失敗（原因未分類）」，不再寫「部分」。升級前留下的小時沒有原因碼，升級後 24 小時內會顯示這個標籤。
- 部分批次失敗的 Warn 行補上原因碼（目前只寫「N 批查詢失敗」）。
- 不為「重試成功」加健康警示：補救成功不需要人處理；次數在 PRTG 維護頁的逐小時診斷與診斷匯出看得到。

### 改動

- B1：`PrtgSnapshotDiagnosticsStore.Record` 新增只記原因碼的結果種類（不動嘗試、成功、跳過的計數）；`MostCommonReason` 排除 `prtg-connect-retried-ok`。健康頁快照卡、PRTG 維護頁鏡像狀態沿用 `LowSamplingText`，文字跟著變，不改版面。
- B2：排程作業頁的診斷匯出新增一節 `prtgSnapshotHours`，資料來自健康頁同一個讀取點（`PrtgSnapshotDiagnosticsService.ReadRecent`，近 24 個完整小時），每小時：嘗試批數、成功批數、原因碼與次數、是否預期暫停。`meta.schemaVersion` 加 1；`guide` 補一段說明。只有計數與固定原因碼，不含感測器或主機。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| B1-1 | 對應函式：上表每一列各一例（含「`Timeout` 且 `IsConnectPhase`」與「`Timeout` 且不是」的兩側） | 單元測試 |
| B1-2 | 整輪建立連線逾時（重試後仍失敗）→ 該小時 `prtg-connect-timeout` 為 1，沒有 `prtg-connect-retried-ok` | 單元測試 |
| B1-3 | 一輪 2 批、1 批 HTTP 500 → `prtg-http-status` 為 1，成功批數 1 | 單元測試 |
| B1-4 | 重試成功 → `prtg-connect-retried-ok` 為 1、`prtg-connect-timeout` 為 0，嘗試與成功批數各加 1，該小時不算取樣不足 | 單元測試；邊界：成功輪數剛好 75% 的小時不算不足、少一輪就算 |
| B1-5 | 6 個取樣不足的小時都是建立連線逾時 → `LowSamplingText` 的最常見原因是「與 PRTG 建立連線逾時」 | `PrtgSnapshotAlertTests` |
| B1-6 | 某小時只有 `prtg-connect-retried-ok`、但因跳過而取樣不足 → 最常見原因不是重試成功那一項 | `PrtgSnapshotAlertTests`；突變：拿掉排除 → 紅 |
| B1-7 | 沒有原因碼、嘗試多於成功的小時 → 標籤是「查詢 PRTG 失敗（原因未分類）」；`git grep "部分批次查詢 PRTG 失敗"` 在程式、測試、現行文件、說明書零命中（改動前先確認判準命中 `PrtgSnapshotAlert.cs`） | 單元測試＋指令 |
| B1-8 | 原因碼長度在 `MaximumReasonCharacters` 內；不含新原因碼的舊診斷 blob 讀得進來並可再寫入 | `PrtgSnapshotDiagnosticsTests` |
| B1-9 | `GET` 逐小時診斷端點回傳新原因碼與次數 | `PrtgSnapshotDiagnosticsApiTests` |
| B1-10 | 守門與既有：`HealthAttentionGuardTests`、`HealthPrtgSnapshotTests`、`LongLivedCollectionGuardTests`、`UiTests\|JsModuleImport\|BehaviorTests\|ApiTimeout`（畫面文字來源變了） | 定向測試 |
| B2-1 | 匯出含 `prtgSnapshotHours`，24 列，欄位如定案；沒有快照紀錄的小時寫 `recorded: false`，不寫成 0 | `RunExportServiceTests` |
| B2-2 | PRTG 未啟用時這一節 `attached` 為 false；同一份資料重複匯出這一節內容相同 | `RunExportServiceTests` |
| B2-3 | 去識別化掃描對新節無命中，`guide` 新段落存在，`meta.schemaVersion` 為 3 | `RunExportDeidentifierTests`、`RunExportServiceTests` |
| B2-4 | `git grep -n "prtgSnapshotHours" docs/WEB-SPEC.md` 有命中；`DocNarrativeGuardTests` 綠 | 指令＋定向測試 |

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

- C1：可疑判定的唯一入口 `PrtgFreshnessStore.IsSuspicious` 改為帶類別判定，狀態變更恆為不可疑。唯一的正式呼叫端是 `PrtgProbeDtos.cs:171`；健康告示（`HealthService.cs:258-262`）、PRTG 維護頁（`prtg-admin.js:1225`）、設定頁（`settings.js:1100`）都讀同一個 `suspicious` 欄位，不需各自改。
- 既有資料：blob 內狀態變更的 `ZeroStreak` 不清除，只是不再判可疑；升級後健康頁的這一項立即消失。

### 測試／驗收

| # | 驗收 | 形式 |
|---|---|---|
| C1-1 | 狀態變更曾有資料、連續 5 次 0 筆 → 不可疑 | `PrtgFreshnessTests` |
| C1-2 | 裝置、感測器、快照、數值四類同樣條件 → 仍可疑 | `PrtgFreshnessTests`；突變：改成全部類別都排除 → 紅 |
| C1-3 | 以真實 blob 內容（狀態變更連續 4 次 0 筆）組健康明細：`prtgFreshness` 裡狀態變更的 `suspicious` 為 false、`zeroStreak` 仍為 4；健康告示的原因清單沒有狀態變更那一則 | `HealthAttentionTests` 或 `HealthServiceTests` |
| C1-4 | `git grep -n "狀態變更不參與" docs/PRTG-SPEC.md` 有命中；`DocNarrativeGuardTests` 綠 | 指令＋定向測試 |

## 8. 批次 D：部署時帶版本識別

- 測試主機從 `C:\Temp\LogForesight` 建置（堆疊路徑），沒有 git，健康頁顯示「建置時未取得版本識別」。README 第 279 行目前只寫「在 git 工作目錄內建置才會帶 commit」，沒有給不在 git 內時的做法。
- 實測（macOS、.NET 10 SDK）：以 `git archive` 取出本專案、不含 `.git` 的副本建置 `LogForesight.Core`，加上 `-p:SourceRevisionId=601cf9a8` 後，組件的 InformationalVersion 是 `1.0.86.0+601cf9a8`；另以不在 git 內的 console 專案確認不帶參數時只有 `1.0.86.0`。Windows 測試主機未實測。
- D1：README 部署段第 2 步補「不在 git 工作目錄內建置時加 `-p:SourceRevisionId=<commit>`」。

| # | 驗收 | 形式 |
|---|---|---|
| D1-1 | `git grep -n "SourceRevisionId" README.md` 有命中；`DocNarrativeGuardTests` 綠 | 指令＋定向測試 |
| D1-2 | 收官時以 `git archive` 的副本、照 README 的指令 `dotnet publish LogForesight.Web`，發行目錄裡 `LogForesight.Core.dll` 的版本字串含 `+<commit>` | 指令（主代理在本機執行） |

## 9. 待決事項

| # | 問題 | 建議 | 理由 |
|---|---|---|---|
| D1 | 主修法用「同輪以新 client 重試一次」，而不是「只改成每次作業換新 client」？ | 兩者都做，以重試為主 | 根本機制未明（2e）；重試在三個假說下都有效或可能有效，換新 client 只在 H1 下有效，但成本小，而且能當實驗排除 H1 |
| D2 | A3「信任指紋或忽略錯誤時不下載憑證」要不要做？ | 做 | 這兩種模式本來就不看憑證鏈（P11），關掉下載沒有安全或功能上的損失；若 H2a 成立，它直接消除原因，PRTG 與 Sentinel 一起受益。若 P-1 查出憑證是自簽、沒有外部網址，A3 沒有作用但也無害 |
| D3 | 要不要把建立連線逾時從 10 秒調長？ | 不調 | 10 秒是全站對外連線的共同設定；調長只是把慢藏起來。先靠 B 的計數看實際發生頻率 |
| D4 | 13:46 那種等候回應逾時要不要處理？ | 不處理，觀察 | 一天 1 次，不足以構成取樣不足；B1 上線後會以 `prtg-response-timeout` 出現在診斷 |
| D5 | 重試成功只寫 Warn、整輪失敗維持 Error？ | 是 | 站台自己補救成功的事不該以錯誤呈現；整輪失敗仍要讓人看得到 |
| D6 | B2 診斷匯出要不要帶快照每小時診斷？ | 帶 | 這一輪就是因為匯出看不到快照，才要另外翻 `error.log`；只有計數與原因碼 |

## 10. 明確不做（本輪定案）

- **憑證指紋、主機群組、派工池**：站台設定，由使用者在測試主機處理（PRTG 維護的擷取參數、NetIQ 維護的連線參數填 SHA-256 指紋；「群組與授權」建群組並啟用派工池）。
- **「讀取 Security 記錄檔被拒」**（每天 1 筆 Warn）：執行站台的服務帳號要加入本機「Event Log Readers」群組，屬主機設定。
- **AI 空回覆**（23 筆詳細診斷全部重試後成功）：機制已處理，不動。
- **缺口補抓單次失敗不寫記錄**（P10）：它有自己的退避與暫停告示，本輪不加。
- **缺口補抓、夜間取數、回填的建立連線逾時重試**：夜間取數與回填經 `PrtgTablePager`，本來就會重試；缺口補抓每分鐘一個請求，失敗下一分鐘再來，不需要同輪重試。
- **調長建立連線逾時**：見 D3。
- **「重試成功」的健康警示、「client 新舊」的診斷欄位**：見第 6 節定案。
- **新的設定項**：本輪不新增任何設定（重試次數固定 1 次、建立連線逾時固定 10 秒）。

## 11. 上線後觀察（使用者在測試主機進行，不是本輪完工條件）

1. 部署到測試主機（建置時帶 `-p:SourceRevisionId`，健康頁版本列應顯示短 sha）。
2. 升級當下會看到的變化：
   - 「PRTG 擷取可疑：狀態變更」立即消失。
   - 「取樣不足」不會立即消失：判定看近 24 個完整小時，升級前的小時還在視窗裡，最常見原因會顯示「查詢 PRTG 失敗（原因未分類）」。不足的小時降到 6 個以下才消失，最慢約 24 小時。
3. 24 小時後匯出診斷，看 `prtgSnapshotHours` 的 `prtg-connect-timeout` 與 `prtg-connect-retried-ok`：

| 結果 | 判讀 | 下一步 |
|---|---|---|
| 兩者都是 0 | H1 或 H2a（A3 生效）其一成立；配合 P-1～P-3 判斷是哪一個 | 結案，BACKLOG 記下結論 |
| `prtg-connect-retried-ok` 大於 0、`prtg-connect-timeout` 是 0 | 排除 H1；原因在本機或 PRTG 端，重試已補救，取樣不受影響 | 依 P 的結果決定是否處理本機憑證設定；程式不再改 |
| `prtg-connect-timeout` 大於 0 | 重試也失敗：H2b 或其他未知原因 | 在失敗時段抓一次封包，看伺服器回應握手的時間；開下一輪 |

## 12. 收官

- 全量測試（Windows、macOS）並記錄與基線的差。
- 現行文件同步，每項以指令驗收：
  - PRTG-SPEC §3b：client 存活範圍、建立連線逾時重試、原因碼表；新鮮度可疑判定排除狀態變更。
  - WEB-SPEC：診斷匯出（`prtgSnapshotHours`、`schemaVersion`）；健康注意事項的說明若引用舊標籤一併改。
  - README 部署（D1）。
  - `docs/BACKLOG.md` 第 778 行「快照取樣不足的根因」：改寫成本輪查到的事實、三個假說與上線後要看的數字。
  - 說明書 `22-system-health.md`、`20-prtg.md`：檢查「取樣不足」段落與新標籤是否一致，有改就跑 `HelpContentServiceTests|HelpWritingGuide`。
  - UI 資料集 `ui-scenarios.json` 的取樣不足情境沿用「一輪快照沒能在採樣間隔內完成」那個原因，不受影響；收官時重跑這兩個情境確認。
- 版號：實作方自查修正時加一次修訂。
- 本文件 `git mv` 進 `docs/archive/`，`docs/archive/README.md` 補索引。

## 13. 多角度檢視

### 13a. 發現與處置

| 角度 | 問的問題 | 發現 | 處置 |
|---|---|---|---|
| 程式 | 重試時釋放 client，並行中的其他批次怎麼辦？ | 一輪最多 3 批並行、共用一個 client，中途釋放會讓其他批次失敗 | 重試改用一次性的新 client，不動共用的（A1 定案、A1-5） |
| 程式 | 新增失敗種類的列舉值，誰會受影響？ | `PrtgTablePager` 的可重試清單以 `Kind` 判斷，新值會讓分頁查詢不再重試這類逾時 | 改成布林屬性，`Kind` 不變（A1 定案、A1-9） |
| 程式 | 判準在邊界上成立嗎？ | PRTG 逾時設定 ≤ 10 秒時兩種逾時分不開 | 一律當等候回應逾時、不重試（A1-7） |
| 程式 | 真實連線的測試會不會每次等 10 秒？ | 會 | 測試注入 `ConnectTimeout` 300 毫秒的 handler（A1-6） |
| 程式 | 原因碼是不是另一套分類？ | 前一版另列了一套，與 `PrtgFailureKind` 重複 | 由一個對應函式從 `Kind` 得出（B1-1） |
| 程式 | 「client 新舊」欄位有用嗎？ | A2 之後幾乎只有一個值 | 刪除 |
| 使用者 | 逾時訊息叫我檢查「逾時設定」，可是那個設定管不到這 10 秒 | 現行文字對建立連線逾時是誤導，測試連線與探測也顯示同一句 | 建立連線逾時用專屬說明（A1-8） |
| 使用者 | 升級後警示還在，是不是沒修好？ | 判定看近 24 小時，升級前的小時還在視窗裡 | 第 11 節寫明預期，並說明那段時間顯示的原因標籤 |
| 使用者 | 你們是不是用重試把不知道原因的問題蓋住？ | 重試成功後健康頁不再提示，問題可能長期存在而沒人知道 | 重試次數記進診斷與匯出；第 11 節列出判讀；BACKLOG 留著根因條目直到有結論 |
| 使用者 | 部署說明只說「要在 git 目錄內建置」，我就是沒有 git | README 沒給做法 | D1，並以本專案副本實測過指令 |
| 管理者 | 填了信任指紋之後行為會變嗎？ | A3 在信任指紋與忽略錯誤兩種模式都生效，判定結果相同 | A3-1、A3-3 |
| 管理者 | 探測頁還看得到伺服器出示的指紋嗎？ | 憑證判定回呼不動 | A3-1 斷言回呼仍掛著 |
| 管理者 | 記錄檔會不會被重試的訊息洗版？ | 每次重試成功一行 Warn，最壞情況每 15 分鐘一行 | 可接受；整輪失敗才附堆疊 |
| 管理者 | 有沒有新的設定要學？ | 沒有 | 第 10 節明列 |
| 整體 | 還有哪些地方引用被改的文字或行為？ | BACKLOG 有一條「快照取樣不足的根因」未結；說明書兩處提到取樣不足；PRTG-SPEC 寫著「單批失敗只記數」 | 第 12 節逐項列入 |
| 整體 | A3 改共用出口，影響到誰？ | PRTG 與 Sentinel 的每一條連線（夜間取數、回填、探測、互動查詢）；AI 不受影響 | A3-3、A3-4；收官全量 |
| 整體 | 匯出格式改版，誰在讀？ | 讀的是人與外部 AI，`guide` 是唯一說明 | B2-3 |
| 整體 | 驗收裡有沒有我測不了的？ | 前一版把實機結果列為完工條件、兩處寫「人工對照」 | 實機部分移到第 11 節並標明不是完工條件；人工對照改成指令 |

### 13b. 設計原則對照

- 單一職責：「是不是建立連線逾時」只在 `PrtgClient` 判定；「例外對應哪個原因碼」只在一個對應函式；「會不會用到憑證鏈」只在 `ServerCertificateTrust`；「可不可疑」只在 `PrtgFreshnessStore.IsSuspicious`。
- 開放封閉：不動 `PrtgFailureKind`，既有以它分支的程式不需要改。
- 不重複：B2 與健康頁讀同一個 `ReadRecent`；失敗說明仍只有 `PrtgFailureText` 一個出口。
- 保持簡單：重試固定 1 次、只針對一種失敗；不新增設定、不新增健康警示、不新增畫面；刪掉用不到的指紋比對。

### 13c. 與既有設計的衝突

- A2 推翻快照 client 重用（第 5 節「推翻的舊設計」）。
- A1 的重試與既有退避：重試在同一輪內、成功不算失敗，退避只看整輪結果（A1-4）。
- A1 的重試與請求配額：重試經同一個 `PrtgRequestBudget`，每批最多多 1 個請求（帳號密碼認證再多 1 個 passhash）；該輪期限不變（A1-11）。
- B1 的新原因碼進 `ReasonCodes` 後，`IsLowSampling` 只看輪數不看原因碼，取樣不足的計數不受影響（B1-4）。
- C 只改可疑判定，不改 `Record`，其他類別的計數與畫面不受影響（C1-2、C1-3）。

### 13d. 四個常見漏洞

- 什麼算一個：原因碼一批記一次；重試成功的那批不記失敗碼。分母為零：沒有快照紀錄的小時在匯出寫 `recorded: false`。
- 破壞性判準：本輪沒有刪除或覆蓋資料。
- 單向閘門：沒有。
- 移除：`PrtgClientSnapshot`、`_clientBinding`、舊標籤字串，各有零命中的驗收（A2-7、B1-7），判準都先在改動前確認會命中。

複檢完成，無新增事項。

## 14. 執行紀錄

| 作業-階段 | 執行者 | 結果 | 驗收 | 落差與處置 |
|---|---|---|---|---|
| 0 | 主代理 | 本文件初版、版號 1.0.86.0 | `VersionRoundGuardTests` | — |
| 0 | 主代理 | 第 2 版：重新評估假說，主修法改為同輪重試，新增批次 P 與 A3 | `DocNarrativeGuardTests` | — |
| 0 | 主代理 | 第 3 版：四個角度複查，修正重試的 client 處理、失敗種類的標示方式、原因碼來源，驗收全部改成可自動執行 | `DocNarrativeGuardTests` | — |
| A1 | 主代理 | `PrtgClientException.IsConnectPhase`、`PrtgFailureText.ConnectTimeout`；快照批次建立連線逾時以一次性新 client 重試，成功記 Warn；測試替身 `SilentTcpListener` | A1-1～A1-10：`PrtgConnectPhaseTimeoutTests`（7）、`PrtgSnapshotHostedServiceTests.A1_*`（8）；定向 `PrtgSnapshot\|PrtgClient\|PrtgFailureText\|PrtgTablePager\|PrtgFetchService\|PrtgBackfill\|PrtgProbe\|Guard\|UserFacingMessage` 1061 通過／2 略過。突變三次皆轉紅：拿掉經過時間下限（當時版本）、拿掉真實連線池條件、重試時釋放共用 client | 判準下限推翻（見 A1 定案）。A1-11 收官補測（`A1_建立連線途中該輪被取消_不重試`）：取消時 `PrtgClient` 擲的是取消、不是 `PrtgClientException`，重試條件根本不會被比對；條件內的 `!batchToken.IsCancellationRequested` 是縱深防護，單獨拿掉不會讓測試轉紅。判準裡「期限權杖沒取消」與「經過時間短於請求逾時」互為冗餘，單獨突變任一條同樣存活（A1-6 的突變因此改打在「真實連線池」條件）。A1-9 以 `PrtgConnectPhaseTimeoutTests` 斷言 `Kind` 不變代替改 `PrtgTablePagerTests`（分頁重試只看 `Kind`，既有 `PrtgTablePagerTests` 全綠） |
| A2 | 主代理 | 快照服務改以 `_operationClient`：作業內第一次取用時建立，`WithOperationScopeAsync` 結束與站台關閉時釋放；移除 `PrtgClientSnapshot` 與 `_clientBinding`；`RecordFailure` 不再負責釋放 | A2-1～A2-7：`PrtgSnapshotHostedServiceTests.A2_*`（4，取代原 H7 重用測試）；`PrtgSnapshot\|Guard\|SettingsBoundClient` 653 通過／1 略過；`git grep` 舊名零命中（HEAD 上 9 處命中，判準有效）；突變：拿掉作業結束的釋放 → 3 紅 | A2-2（同一輪快照與範圍工作共用一個 client）由既有用途測試（`:2956`、`:2991`）與 A2 成功輪「只建立一個 client」共同涵蓋。A2-3（輪外範圍工作結束後釋放）收官補測 `A2_輪外範圍工作結束後client已釋放`。**規劃遺漏**：A2 只列出要改寫 `PrtgSnapshotHostedServiceTests.cs:3161`，收官全量才發現 `ExternalCallLimitTests.快照_設定不變連續兩輪只建一次client` 守著同一個被推翻的重用契約（兩輪只建一次）；依「推翻的舊設計」改為 `快照_每輪只建一個client_不跨輪重用`（兩輪各一個，仍守「輪內不逐批新建」），同檔「改 PRTG 網址會重建 client」照舊通過、未改 |
| A3 | 主代理 | `ServerCertificateTrust.UsesSystemChain`；`OutboundHttp.CreateHandler` 改收信任物件，不採用系統憑證鏈時設 `DisableCertificateDownloads`（撤銷維持不查）；`SentinelClient` 補 `Handler` 存取點 | A3-1～A3-4：`OutboundTrustBoundaryTests.A3_*`（8，含一例實際發起 TLS 交握、確認原則設定不被拒絕）；`OutboundTrustBoundary\|ServerCertificateTrust\|SentinelClient\|PrtgClient\|PrtgConnectPhase\|Netiq\|Guard` 1056 通過／1 略過；突變（一律關閉下載）→ 2 紅 | 「關掉後 Windows 建立憑證鏈不連外」仍未實測，屬第 11 節上線後觀察 |
| B1 | 主代理 | `PrtgSnapshotFailureReasons`（原因碼常數、`For` 對應函式、`All`）；每批失敗與重試成功的原因碼在記憶體累計，輪末與嘗試／成功數同一次寫入（`RecordBatchCounts` 多收原因碼）；`ReasonLabel` 補 7 個標籤、`batch-failed` 改「查詢 PRTG 失敗（原因未分類）」；`MostCommonReason` 排除重試成功；部分失敗 Warn 行帶原因標籤與批數；逐小時診斷 DTO 新增 `failures`，維護頁「原因」欄一併列出；PRTG-SPEC §3b 同步 | B1-1～B1-10：`PrtgSnapshotAlertTests.B1_*`（對應函式 9 例＋標籤＋最常見原因＋75% 邊界兩側）、`PrtgSnapshotHostedServiceTests.B1_*`（3）、`PrtgSnapshotDiagnosticsTests.B1_8_*`（2）、`PrtgSnapshotDiagnosticsApiTests.B1_9_*`；定向 `PrtgSnapshot\|Health\|LongLivedCollection\|Calibration\|PrtgAdmin\|UiTests\|JsModuleImport\|BehaviorTests\|ApiTimeout\|Guard\|Authorization\|ControllerRouteSnapshot` 2830 通過／1 略過；`git grep "部分批次查詢 PRTG 失敗"` 零命中（改動前命中 `PrtgSnapshotAlert.cs:53`）；突變（拿掉重試成功的排除）→ B1-6 紅 | 規劃寫「`Record` 新增只記原因碼的結果種類」，實作改為併進 `RecordBatchCounts`：每輪仍只讀改寫一次 blob（既有「一輪只寫一次」測試守著），少一種結果種類。維護頁「原因」欄原本只列跳過原因，不加 `failures` 的話逐小時診斷看不到失敗原因，與第 13 節「次數在維護頁看得到」不符，故一併補上（不改版面，同一欄多列項目） |
| B2 | 主代理 | 診斷匯出新增 `prtgSnapshotHours`（`RunExportService` 多收 `snapshotHours` 讀取委派，DI 接 `PrtgSnapshotHostedService.Diagnostics.ReadRecent`）；`meta.schemaVersion` 3；`guide` 補【PRTG 數值快照】段；WEB-SPEC 匯出內容同步 | B2-1～B2-4：`RunExportServiceTests.B2_*`（4）；`git grep prtgSnapshotHours docs/WEB-SPEC.md` 有命中；定向 `RunExport\|DocNarrative\|Guard\|Authorization\|ControllerRouteSnapshot` 1238 通過／2 略過（既有 `第64輪_…isToday…` 斷言 `schemaVersion` 2，隨定案改為 3）；突變（拿掉 PRTG 未啟用的條件）→ B2-2 紅 | 每小時多帶 `targets`、`skips`、`recorded`（定案只列嘗試、成功、原因碼、預期暫停）：判讀取樣不足要用目標數算每輪批數，`recorded` 是定案要求的區分 |
| C1 | 主代理 | `PrtgFreshnessStore.IsSuspicious(category, entry)`：狀態變更恆不可疑；唯一正式呼叫端 `PrtgFreshnessDto.FromStore` 帶類別；PRTG-SPEC §3 補「擷取新鮮度」條目（含「狀態變更不參與」）與建立連線逾時的失敗說明，WEB-SPEC 健康原因同步 | C1-1～C1-4：`PrtgFreshnessTests.C1_*`（6，含四類兩側與 DTO 明細）；既有 5 例改帶類別；突變（全部類別排除）→ 4 紅；`git grep "狀態變更不參與" docs/PRTG-SPEC.md` 有命中；定向 `PrtgFreshness\|Health\|PrtgProbe\|DocNarrative\|Guard\|Feedback85` 602 通過／2 略過 | C1-3 改以 `PrtgFreshnessDto.FromStore`（健康告示 `HealthService` 直接取它的 `Suspicious` 列）驗證，不另組整份健康明細：`HealthService` 的組裝要整個站台依賴，健康告示對這一項沒有自己的判定 |
| D1 | 主代理 | README 部署第 2 步補「沒有 `.git` 時加 `-p:SourceRevisionId=<commit>`」；BACKLOG「快照取樣不足的根因」改寫為「快照建立連線逾時的根因」（事實、已做處置、上線後依原因碼判讀）；說明書 `22-system-health.md`、`20-prtg.md` 核對後不需改（沒有引用舊標籤，「先看站台連續性、再檢查 PRTG 連線」的指引仍正確） | D1-1：`git grep SourceRevisionId README.md` 有命中；D1-2：`git archive` 的副本照 README 指令 `dotnet publish LogForesight.Web -c Release -p:SourceRevisionId=9c5777b9`，發行目錄 `LogForesight.Core.dll` 的版本字串為 `1.0.86.0+9c5777b9`（macOS）；UI 量測：新增情境「PRTG維護-快照逐小時診斷-失敗原因」（含失敗原因最多的一列），與既有兩個取樣不足情境在五個寬度六項量測皆 0 | Windows 測試主機的發行未實測（第 11 節） |

## 15. 體檢交接

- **全量測試（macOS，2026-12-19）**：總計 13,646，13,613 通過／1 失敗／32 略過，4 分 31 秒。唯一失敗是 `ExternalCallLimitTests.快照_設定不變連續兩輪只建一次client`（守著被 A2 推翻的重用契約，規劃遺漏，見 A2 列）；改寫後定向重跑 `ExternalCallLimitTests|PrtgSnapshotHostedServiceTests.A` 22 通過。改寫的只有該測試，沒有再跑一次全量（只改了一個測試的斷言，定向已涵蓋）。
  與基線比：macOS 13,556 → 13,614 通過（+58，本輪新增測試），略過 32 不變。Windows 全量未跑。
- **未驗證**：Windows 上關閉憑證下載後建立憑證鏈不連外、Windows 測試主機以 `SourceRevisionId` 發行、測試主機上建立連線逾時是否消失——都屬第 11 節上線後觀察。
- **版號**：1.0.86.1（實作方自查修正加 1 次修訂）。
- **實作方自查（2026-12-19）**：逐段比對 diff 與規劃、追原因碼的全部消費端（健康頁、PRTG 維護頁、校準匯出、診斷匯出）、client 取用點都在作業範圍內、`IsSuspicious` 只有一個呼叫端、passhash 每次作業重取已列入成本、診斷 blob 多出的原因碼遠低於 4 MiB 上限，沒有發現行為缺陷。修正三處文字：`_operationClient` 上方殘留舊「重用中的 client」摘要（同一欄位兩個 `<summary>`）、`CurrentClient` 與 `SettingsBoundClient` 的註解仍把快照服務列為重用者；說明書 `22-system-health.ai.md` 補「狀態變更不參與擷取可疑」。定向 `HelpContentServiceTests|HelpWritingGuide|DocNarrativeGuard|PrtgSnapshotHostedServiceTests|SettingsBoundClient` 183 通過。
  已知取捨（不改）：建立連線逾時重試成功、但回應沒通過哨兵檢查時，該批同時記「重試成功」與「其他原因」——重試成功指的是連線，批次失敗另計。
- **給體檢的重點**：`PrtgClient.IsConnectPhaseTimeout` 的判準（2026-12 實作定案推翻了經過時間下限，理由在 A1 定案）；`FetchFilteredAsync` 重試與共用 client 的互動；`RecordBatchCounts` 併入原因碼後「一輪只寫一次 blob」的既有測試；匯出 `schemaVersion` 3 的消費端。

## 16. 體檢輪修正（2026-12-19）

實作與自查：Claude Opus 5.5。體檢：Claude Fable 5.2（未參與實作）。範圍：`dev@4c7ef8c5..51d1b868` 全部正式碼 diff、規劃第 5～8 節逐條契約與驗收、本輪分支的 CI 紀錄。

| # | 哪裡 | 症狀 | 修法 | 迴歸測試 |
|---|---|---|---|---|
| 1 | `PrtgSnapshotHostedServiceTests.A1_建立連線途中該輪被取消_不重試` | 分支上的 Windows CI 自 A1 起每次推送都紅（最後一次 13,628 通過／1 失敗）。取消從該輪開始起算 100 毫秒，CI 機器上還沒建立 client 就取消，`Assert.Single(created)` 拿到空集合。交接節寫「Windows 全量未跑」，CI 其實每次都跑了 | 取消改從 client 建立那一刻起算 50 毫秒（仍早於 300 毫秒的連線逾時）；正式碼沒有問題 | 同一測試；本機連跑 5 次通過 |
| 2 | `PrtgClient.IsConnectPhaseTimeout` | 判準是「經過時間短於請求逾時」。計時器依系統時鐘刻度觸發（Windows 約 15 毫秒），請求逾時實際可能比設定值早幾毫秒到；取 passhash 的路徑沒有期限權杖可以擋，主路徑在兩個計時器先後顛倒時也擋不住。這時等候回應逾時會被標成建立連線逾時，快照對已送到 PRTG 的查詢重試一次，原因碼也記錯。屬讀碼推論：macOS 的時鐘刻度細，重現不出來 | 判準改為「經過時間落在連線逾時與請求逾時的中點之前」，抽成 `ElapsedIndicatesConnectPhase`（純函式）。建立連線逾時的經過時間不會超過連線逾時太多，中點兩側都有餘裕 | `PrtgConnectPhaseTimeoutTests.經過時間_落在兩個逾時的中點之前才算建立連線逾時`（10 例，含貼著請求逾時的 59,990 毫秒）與 `…連線逾時不設限時…`；突變：改回「短於請求逾時」→ 3 例紅 |
| 3 | `docs/PRTG-SPEC.md` §3b | 「建立連線逾時以一次性新 client 重試」在同一節寫了兩次；失敗說明的判準敘述要跟著 #2 改 | 第二處只留「重試成功時記 `prtg-connect-retried-ok`」；判準改寫為中點 | `DocNarrativeGuardTests` |

查過、沒有問題的地方：

- `WithOperationScopeAsync` 沒有巢狀呼叫，三個 `GetClient` 取用點都在作業範圍內；設定變更被吞掉的取消也會經 `finally` 釋放 client。
- 重試成功的 Warn 從並行批次內寫出：正式站台的快照服務沒有指派 `Console`，只走 NLog，沒有共用可變狀態。
- `IsExpectedPause` 只看五個跳過原因碼；新的失敗原因碼不會讓預期暫停的小時變成取樣不足，也不會反過來。
- 診斷匯出的接線用 `GetRequiredService<PrtgSnapshotHostedService>`：該服務無條件註冊為 singleton，匯出不會因此失敗。
- 逐小時診斷端點的 `failures` 只取 `PrtgSnapshotFailureReasons.All` 裡的碼，與 `reasons`（文字）不重複列。
- A3 的憑證鏈原則只在判定不採用系統憑證鏈時設定，撤銷檢查維持不查；判定回呼照樣掛著。

與規劃的落差（不改，記錄）：

- A1-9 規劃點名在 `PrtgTablePagerTests` 新增一例，實作放在 `PrtgConnectPhaseTimeoutTests.分頁查詢_建立連線逾時仍算可重試的逾時`，斷言的是 `Kind` 仍為 `Timeout`（分頁的可重試判斷只看 `Kind`），沒有實際跑分頁器。
- A3 的測試類規劃暫名 `OutboundHttpTests`，實作併入既有的 `OutboundTrustBoundaryTests`。
- `ConnectRetriesSucceeded` 計數只有測試讀取；正式的次數看逐小時診斷的原因碼。

版號：1.0.86.2（換模型體檢修正加 1 次修訂）。

測試（macOS，最終的樹）：總計 13,657，13,625 通過／0 失敗／32 略過，4 分 52 秒。Windows 以本輪分支尖端的 CI 為準，結論記在終檢輪。

## 17. 終檢輪（2026-12-19）

- 體檢修正、文件普查與基線更新都在 `feature/feedback-86` 提交完，對最終的樹跑過 macOS 全量。dev 自分支起點（`4c7ef8c5`）沒有移動，併入後的樹與分支相同，併入後不重跑全量。
- 文件：`CLAUDE.md` 測試基線更新；`docs/PRTG-SPEC.md` 見上表 #3；`docs/BACKLOG.md` 的「快照建立連線逾時的根因」保留到測試主機有結論；`README.md`、`docs/WEB-SPEC.md`、說明書與程式一致，沒有再改。
- 仍未驗證（都要在測試主機看，見第 11 節）：有填指紋或忽略憑證錯誤時 Windows 建立憑證鏈不再連外、以 `SourceRevisionId` 在 Windows 發行、建立連線逾時是否消失。
- 分支尖端 `c00b69ba` 的 CI：Windows 13,640 通過／17 略過、macOS 13,625 通過／32 略過，兩個平台都綠（本輪分支第一次 Windows 全綠）。
- 終檢無新發現。
