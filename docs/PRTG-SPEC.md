# PRTG 整合規格

PRTG 是環境內既有的監控系統，提供連續的數值時序與狀態變更。LogForesight 把它鏡像到本地資料庫，
作為 NetIQ 事件之外的第二種訊號來源。本文件只描述現況；決策來龍去脈見 `docs/archive/README.md`。

## 1. 定位與邊界

- **主檔以 NetIQ 為準**：主機身分只來自主機主檔（`lf_blobs` 的 `hosts`）。PRTG device 以 IP（退路為名稱，§4）對應過去；
  對不到就跳過，不猜測、不自動建立主機。
- **畫面只呈現主機清單內的主機**：PRTG 相關畫面、執行紀錄與里程碑只談主機清單內的主機及其對應裝置（主機口徑：已對應／未對應主機、名稱不一致；
  `PrtgHostCoverage` 是唯一判定），不列 PRTG 端有、主機清單沒有的 device，也不報 PRTG 全站裝置數。例外三處，頁面明示「含不在主機清單內的裝置」：
  環境探測（全站診斷，§6）、資源守門預覽（PRTG／Sentinel 伺服器本身，§12）、人工指派時的裝置搜尋（管理者主動輸入條件，§4a）；
  另外「監看範圍外資料」的涉及裝置名稱預設收合（確認清除前才看，§3c）。
- **兩個來源各自取數、各自失敗隔離**。沒有「PRTG＋NetIQ」的合併規則平台；合成發生在主機日結論層：
  PRTG finding 進當日 `lf_top_issues`、單向上調日風險、以獨立區塊進 AI prompt（§9）。
- **數值可信＝三條件**（§9b）：該日對應有效、該小時是可用列、單位可判。不再加其他閘門。
- **PRTG 不觸發即時信**：即時告警信排除 PRTG 問題；日／週摘要含 PRTG 段（郵件設定見 docs/WEB-SPEC.md §9.9b）。
- **模組可完整停用**：`PrtgEnabled` 預設關閉，關閉時夜間擷取、快照與回填完全短路（環境探測例外，§6）。每日管線、手動同步、回填與快照各用一個
  `PrtgOperationScope`，在 HTTP 請求前後與安全點重讀設定與監看範圍（人工對應／IP 排除與 `prtg_scope_revision` 同交易提交），變更後不開新請求、已提交資料保留。
  範圍柵欄由 `PrtgScopeRevisionReader` 產生，各作業取不同的讀法：`Read()` 含範圍版本、監看政策與規則庫的 blob 版本，再加 Sentinel 與主機指紋，
  每日管線與完整環境探測使用，存規則或政策會中止當趟；`ReadStructural()` 不含政策與規則版本，手動同步結構使用；
  `ReadRawSemantic()` 是 `ReadStructural()` 再加監看政策兩份清單的內容雜湊，回填、快照與資料流驗證的作業期間使用——存規則、或政策裡與縮圈無關的編輯不會中止進行中的作業。
  例外（仍以含規則的 `Read()` 為準，存規則會使其失效）：完整回填的預覽確認與續跑水位、快照的狀態補抓佇列雜湊
  （佇列雜湊會持久化，改用不含規則的版本需要一次升級遷移，列在 docs/BACKLOG.md）。

## 2. 資料表（`lf_prtg_*`）

遵守 `docs/DB-SPEC.md` 的命名與可移植規範；建表走 `EnsureCreated`（新 DB）＋ `SchemaUpgrader` 冪等 DDL（既有 DB）。

| 表 | 內容 | 鍵 | 保留期 |
|---|---|---|---|
| `lf_prtg_devices` | device 結構鏡像（全站） | `objid` | 不依保留期清；同步成功後刪本趟沒出現的裝置（§3c） |
| `lf_prtg_sensors` | sensor 結構鏡像（只含取數範圍內裝置，§3c） | `objid` | 不依保留期清；同步成功後刪本趟沒刷新的列（§3c） |
| `lf_prtg_state_changes` | 狀態變更與訊息 | 自增 `id`，去重 `(sensor_objid, changed_at)` | `PrtgRetentionDays` |
| `lf_prtg_values` | hourly 數值 | 自增 `id`，唯一 `(sensor_objid, period_start)` | `PrtgRetentionDays` |
| `lf_prtg_host_map` | 主機對應（按日） | `(map_date, device_objid)` | `PrtgRetentionDays` |
| `lf_prtg_manual_map` | 人工主機對應 | `device_objid` | 不清 |
| `lf_prtg_value_fill_attempts` | 數值缺口補抓的詢問紀錄（§3d） | `(sensor_objid, day)` | 依 `day`：`PrtgRetentionDays`，另每天清除補抓範圍外的列 |
| `lf_prtg_ip_excludes` | IP 排除清單（§4b） | `ip` | 不清 |

- 清理依 `created_at`（不是事件時間）並走 `BatchedPrune`：重跑舊日期時依事件時間清會讓剛補的資料立刻消失。
- `lf_prtg_sensors.category`／`category_source`：結構同步後依 type 對照自動分類（`category_source=auto`，值見 `PrtgSensorCategories`：
  traffic／disk／cpu／memory／availability／hardware）。對照＝設定 `PrtgSensorTypeCategoryOverrides`（§7）優先，再查內建
  `PrtgSensorTypeCategoryMap`（availability＝`Ping`、`Port`、`HTTP`、`SNTP`、`DNS (DEPRECATED)`、`FTP`、`RDP (Remote Desktop)`、`Cisco IP SLA`；
  hardware＝`SNMP Cisco System Health`；其餘四類為主要 SNMP／WMI type）。`SNMP Linux Load Average` 刻意不歸 cpu（不是百分比）。
  自動分類只動 category 為 null 或來源為 auto 的列；來源不是 auto 的非 null 分類永不動，結構同步本身不寫這兩欄。
  消費端：規則挑選（§9）、跨來源佐證（§9）、未回報提示（§9）、數值評估（§9b）、資源守門（§12）。

### 資料品質旗標（`PrtgDataQuality`）

| 值 | 意義 | 會寫入 |
|---|---|---|
| `ok` | `historicdata` 整小時真平均 | 是（激進策略夜間取數、回填） |
| `sampled` | 快照（§3b）自行平均的小時值；`min_value`／`max_value` 為樣本極值，`coverage`＝樣本數 ÷ 期望樣本數 × 100 | 是 |
| `unknown` | PRTG 回報 unknown，或 coverage 為 0 | 是（數值欄 null） |
| `nodata` | 該時段沒有資料 | 是（數值欄 null） |
| `observed` | 狀態變更表專用：站台依 PRTG 當下狀態補上的狀態列（§9「依現況對帳」），不是 PRTG 的訊息紀錄 | 是（`lf_prtg_state_changes`） |

`paused`（暫停的 sensor 整段不抓）與 `untrusted`（尚無判定來源）是保留常數，不會寫入。

- 同一（sensor, 小時）的覆蓋規則：

  | 寫入 ＼ 既有 | 無 | `ok` | `sampled` | `nodata`／`unknown` |
  |---|---|---|---|---|
  | `ok`（historicdata） | 新增 | 覆蓋 | 覆蓋 | 覆蓋 |
  | `nodata`／`unknown`（historicdata） | 新增 | **不動** | 覆蓋 | 覆蓋 |
  | `sampled`（快照） | 新增 | 不動 | 以 coverage 加權合併 | 不動 |

  空值不蓋 `ok`：兩者都出自 PRTG 的小時紀錄，先回過值、之後回空只可能是 PRTG 端的歷史已清除。空值仍蓋 `sampled`：PRTG 說那個小時沒有量到時，沒有依據認定快照值才對（快照樣本取自感測器最近值，不檢查新鮮度）。
  被擋下的列不更新 `created_at`、不計入 `UpsertValues` 回傳的寫入筆數。快照批次 ID 與 `lf_prtg_sampled_batches` 同交易提交，重試不重複合併。
- **可用列**＝`ok`，或 `sampled` 且 `coverage ≥ 75`（`PrtgValueUsability.SampledMinCoverage`）。校準（§11）、數值評估（§9b）只認可用列。資料庫端的可用列判定只定義在 `PrtgValueRowUsability.Usable`（一棵 `Expression`，SQLite 與 SQL Server 共用；投影內以 `IsUsable` 等標記呼叫、查詢送出前 `ExpandPrtgUsability()` 展開）；PRTG 回應 JSON 欄位讀取只走 `PrtgJson.GetString`／`GetLong`（字串、數字、布林皆容錯，欄位缺席回 null）。
- `lf_prtg_state_changes.quality`：PRTG messages 取回的列寫 `ok`，依現況對帳補上的列寫 `observed`（§9）。

## 3. 擷取

每日擷取是夜間批次（`AnalysisOrchestrator.RunAsync`）內與本機分析、NetIQ 並行的第三條路徑；PRTG 失敗不讓整趟分析失敗，只有取消訊號穿透。

**早退 `disabled`**：管線開頭先過 `PrtgDailyPipeline.DisabledReason`，前置條件不成立就不建連線、不送任何請求，趟次結局為 `disabled`（`BatchRun.PrtgOutcome`），原因寫在趟次層 `BatchRun.PrtgOutcomeNote`（早退沒有逐日統計，不放 `PrtgDays`）：未啟用→「PRTG 未啟用」；已啟用但位址空白或目前認證模式的憑證沒填完整→「尚未設定認證資訊」；憑證密文存在但用目前金鑰解不開（金鑰檔與資料庫不相符）→「憑證無法解密，請到 PRTG 維護頁重新輸入」。判定讀 `PrtgClientFactory.CredentialState`（`ok`／`not_configured`／`undecryptable`），與回填、結構同步、探測、快照、資源守門的閘門同一個出口；`undecryptable` 先於帳號缺漏判斷。畫面呈現見 docs/WEB-SPEC.md §9.10。

**順序**：裝置結構同步 → 主機對應（§4）與取數範圍（§3c）→ 範圍內感測器結構與狀態變更同步 → 狀態規則評估（§9）→
數值就緒度與數值規則（§9a、§9b）→ 跨日標註、抑制 → 發佈 finding 登錄簿並補追加已落地主機日 → 觸發式數值取數（§3a）。

**同日續補**：同日下一趟沿用同步時，只對上一趟留下的待補裝置補感測器與狀態變更（`FetchPendingDevicesAsync`，不做過期清除），補完重評；已完成的裝置零請求。手動趟與隔日第一趟走完整同步。

**同日多窗口**：排程趟（Full 範圍）若本趟每一天在同日最新的 `PrtgDayStat.SourceSynced` 都為真，跳過 `FetchDayAsync`（結構同步、狀態變更、主機對應重算、範圍清除、夜間同步狀態），規則評估、發佈、補追加與觸發式取數照跑，全部讀本地鏡像，所以這一趟新落地的主機日仍拿得到 finding。`SourceSynced` 只在 Full 範圍、同步未失敗、沒有影響歷史的失敗且主機對應完成時為真；個別 sensor 取數失敗不影響它。手動與指定主機更新一律重做。白天改的主機對應要到下次重算（隔天排程或手動同步）才生效。觸發式取數排除該日已有 24 列 `ok` 小時值的 sensor；`sampled` 不算，不足 24 列整日重取，只回 nodata 的 sensor 每個窗口重取。

**排程補評估**：排程趟被中斷、或因憑證沒設定／解不開而早退（沒有逐日統計）的那一晚，其對應日子也入選，憑證修好後自然補回（「PRTG 未啟用」的早退不算）。逐日統計（`PrtgDayStat.NeedsReevaluation`）記下「該日未完整評估並發佈、結構同步失敗，結構（裝置鏡像、全站感測器分頁）沒有取齊或狀態變更階段擲例外（`PrtgFetchResult.HistoryAffectingFailure`），或還有待補裝置」——永久失敗的裝置（如已刪除的 404）不進待補，分類填入、數值階段的失敗不影響已落地資料，都不標重評；排程觸發且範圍為全部主機時，`PrtgReevaluationPlanner.Select` 從最近 7 天的執行紀錄挑出這些日子（同一日以最晚一趟為準；當機而沒留下逐日統計的排程執行，以其處理的資料日入選），與昨天聯集一起評估。**站台停跑的日子**也入選：最近 7 天內某日沒有逐日統計、隔天也沒有任何排程取數趟（行程不在，不是取數失敗），且不早於最早一份有 `ok` 列的主機對應（`EfPrtgStore.GetEarliestOkHostMapDate`，全新站台不對啟用前的日子評估）。手動立即執行不自動併入。已知限制：同一日之後若有「指定主機更新」的成功紀錄，會蓋過先前全範圍的失敗。

**回望多日**（「立即執行」回望 N 天且範圍為全部主機；其餘只處理昨天）：結構同步與狀態變更只做一次；對應只重算最新一天，較舊日期沿用該日或之前最近一日
（往回 31 天，`PrtgTriggeredValueFetcher.HostMapLookbackDays`；找不到時沿用之後最早一份，§4）。規則評估兩段：先逐日評估並映射，再逐日跨日標註、抑制、發佈、補追加。
`silent` 與數值規則只評估最新一天。每日結果存 `BatchRun.PrtgDays`。

**AI 完整性保證**：AI 判讀以 `SchedulerRunState.FindingsWaitCutoff` 擋住本趟 PRTG 處理範圍內的待補，`prtg-findings-ready` 後才放行；
寫回前比對 PRTG 證據指紋（`TryAttachAiResult`），不符即拒絕並維持待補；事後追加 finding 若指紋改變且風險非低，重新標記 AI 待補。
取消或逾窗未發佈的日子補發空集合，隔晚補評估重附 finding 後再判一次。週檢（`WeeklyCheckupService`）是取數執行內唯一同步呼叫 AI 的地方，
其餘判讀都由 AI 排程處理，順序與閘門見 docs/WEB-SPEC.md §9.10。

| 階段 | 端點 | 寫入 |
|---|---|---|
| 1. device 結構 | `table.json?content=devices`（全站） | `UpsertDevices` → 刪本趟沒出現的裝置 → 主機對應與取數範圍 |
| 2. sensor 結構 | `content=sensors&id=<裝置>`（範圍內逐台；超過 500 台改全站分頁再濾） | `UpsertSensors`（不覆蓋分類欄）→ 刪本趟沒刷新的列 |
| 3. 狀態變更 | `content=messages&id=<裝置>&filter_drel=…`（範圍內逐台） | `AppendStateChanges`（一個區間一次取完、依日分桶、去重） |
| 4. hourly 數值 | `historicdata.json?avg=3600` | `UpsertValues`；觸發式（§3a），只在激進策略執行（§3b） |

各階段獨立 try/catch，任一失敗其餘照跑；每個失敗都經 `PrtgFetchService` 內的 `Fail` 計數並留下原因（`PrtgFetchResult.StageFailures`），
逐日說明與執行詳情的重要紀錄據此說出是哪個階段失敗。沒有規則、沒有任何對應的日子仍算評估完成，不會每晚被挑回重評。共同規則：
- **分頁只有一份實作**（`PrtgTablePager`，`count` 5000、寫入批次 500）：空頁／未滿頁／本頁沒有新列任一成立即停（PRTG 在 `start` 超出範圍時夾到末頁）；
  頁數上限 `max(⌈treesize ÷ 頁大小⌉ + 2, 400)`，未收斂擲 `PrtgPagingNotConvergedException`。一律帶 `sortby=objid`。
  **形狀與筆數檢查**：第一頁回應不是物件或缺少該 content 的陣列，視為未收斂（不當成 0 筆成功）；後續頁形狀異常視為結尾。
  結束時比對 `treesize`：讀到筆數少於它（非「依時間提早停止」）擲 `PrtgPagingNotConvergedException`，已寫出的資料保留但該階段記為失敗，沒讀到的不能當成已刪除；
  `messages` 搭配 `filter_drel` 時 `treesize` 是否為過濾後筆數尚未證實（實機固定 100 萬），不擲例外、不寫警告，階段結束印一行彙總台數。
- **分頁等待重試**（`PrtgTablePager.FetchAsync` 單點，由 `PrtgFetchService` 的 `retryTransientPaging` 開啟）：只包「單次請求本身」，每次 pager 執行（整個 devices／sensors／messages 讀取）**共最多 2 次**重試，不是每頁各 2 次；第 1 次重試前等 15 秒、第 2 次前等 60 秒（`RetryDelays`，暫定值），以 Polly 重試管線實作、等待走可注入的 `TimeProvider`（預設是 PRTG 用戶端的配額時鐘，測試的共用配額池為加速時鐘），等待期間取消令牌生效（只有「OCE 且呼叫端取消」才是使用者取消）；等待長度固定，不讀 `Retry-After`（逐顆取數的暫停閘才依 `Retry-After`）。只對 `PrtgClientException.Kind` 為 `Timeout`、`Transport`，或 `HttpStatus` 且狀態碼為 5xx／429 者重試（`IsRetryable`，不比對訊息字串）；401／403／其他 4xx、`Credential`（含已黏住的憑證失敗）與 `Other` 立即擲出，不重試也不等待。重試只寫 Info（PRTG 慢的夜晚不讓趟次變「有警告」），用盡後的最終失敗照舊由呼叫端記錄。開啟的路徑只有夜間管線、結構同步與歷史回填；探測、快照與資源守門維持單次失敗即回報；逐顆 `historicdata` 不重試。
- **逐台階段的暫停閘與待補**（`PrtgFetchService.RunDevicesWithPauseAsync`，逐台 sensors 與 messages 共用；開啟重試的路徑才等待）：逐台路徑不用上一條的分頁重試，避免兩層等待疊加。任一台可重試失敗就拉起共用暫停閘（與數值取數同一份 `PauseSession`：15、60、180 秒加誤差、`Retry-After`），暫停期間不佔併發名額、不送新請求；失敗的台在全部送完後重排一次。明確不成立的 4xx（如已刪除的 404）不重排也不進待補。連續 10 台或總暫停將達 15 分鐘就停損，剩餘裝置不送請求，並進入實例層冷卻，同一趟後面的階段直接記待補；下一趟是新實例。沒完成的裝置記入逐日統計 `PendingSensorDevices`／`PendingMessageDevices`（`null`＝舊紀錄未知），該日 `NeedsReevaluation=true`、`Outcome=partial`，`SourceSynced` 仍為真（已完成的裝置是完整的）。單台失敗不算影響歷史。過期感測器清除只針對完成同步的裝置。**同一波在途請求只算一次**：閘帶世代號，送出前記下、回來比對，不一致的失敗不讓序列前進，不一致的成功也不歸零（數值路徑同樣適用）。狀態卡：進度軌顯示「PRTG 回應異常，暫停中（第 N 次，約 X 秒後重試）」與「PRTG 已停止本趟取數，N 台待補」。
- **失敗說明**（`PrtgFailureText` 單一對照，給使用者的訊息說明在前、原文附後並截斷到 500 字，原文先遮蔽憑證）：逾時「等候 PRTG 回應逾時…」、建立連線逾時「與 PRTG 建立連線逾時…」（`PrtgClientException.IsConnectPhase`：真實連線池、本 client 的請求期限沒到、經過時間落在連線逾時與請求逾時的中點之前——請求還沒送到 PRTG；`Kind` 仍是 `Timeout`，分頁與數值取數的重試判斷不變）、連不上「連不上 PRTG 伺服器…」、認證失敗「PRTG 認證失敗：…」、伺服器放棄（HTTP 200 的空白 OK 頁）「PRTG 回應 OK 但沒有回資料…」；HTTP 400 帶出 PRTG 本文的 `<error>` 文字。使用者按停止（OCE 且 ct 已取消）照舊判為取消，不走這份說明。初始化連線失敗：`PrtgClientException` 沿用其訊息，其餘例外只給固定說明、原文進記錄檔。
  維護頁結構同步的狀態欄位（`LastErrorMessage`）走 `PrtgFailureText.ForStatus`：`PrtgClientException` 的訊息照留（已保證不含憑證，是判斷帳密、網路、逾時的依據），其他例外只給「發生非預期的錯誤（型別名），詳細原因見記錄檔」，原文只進主控台與記錄檔。
- **數值取數的暫停與補抓**（`PrtgFetchService.FetchValuesAsync` 單點，夜間階段 4、觸發式取數、回填共用；常數在 `PrtgValueFetchRetryPolicy`，不開放設定）：逾時、連線失敗、5xx、429 與 PRTG 空白「OK」頁（`PrtgFailureKind.EmptyPage`：HTTP 200 但內文只有 `<B class="no-content">OK</B>`，PRTG 在伺服器端放棄處理時這樣回，不是認證錯誤）時全部工作共用一個暫停閘，依序等 15、60、180 秒（之後維持 180，加 0～20% 誤差，`Retry-After` 較長時取它），成功一顆就歸零；閘已拉起時其他顆的失敗不讓序列前進。失敗的顆在全部送完後逐顆補抓一次，補抓不推進進度。實際總暫停將達 15 分鐘就停損（另有「連續 10 次可重試失敗」的保險，同一個閘內只算一次，正常時鐘下總暫停上限一定先到，它只防時鐘不走的情況）：剩餘的顆計失敗、不送請求，同一個服務實例冷卻 10 分鐘（期間呼叫直接回全部失敗），避免觸發式輪詢與逐日回填反覆打停機的 PRTG；觸發式輪詢在冷卻期內碰到的新問題主機不算已抓，冷卻結束的下一輪再抓。401、403、其他 4xx、解析與寫入失敗不暫停也不補抓。暫停與補抓寫 Info，停損寫 Warn。PRTG 完全不回時，約 20 分鐘內由總暫停上限停損，與併發數無關。
- **去重鍵是該 content 真正的唯一鍵**：預設 objid；messages 的 objid 是發出訊息的 sensor，列鍵為「objid＋時間」。
- **狀態變更逐裝置查**（`PrtgFetchService.FetchStateChangesRangeAsync`）：區間＝最早目標日前一天到今天；不對 `id=0` 查（實機 treesize 封頂 100 萬、
  `count=5` 也逾時）。
- **涵蓋區間與接續**（`PrtgStateCoverage`，blob `prtg_state_coverage`，每台裝置一段「狀態變更已完整取回」的連續區間）：取到今天時，每台裝置的起點＝「上次取到那天的前一天」與本趟起點取較早者，停跑幾天後恢復的第一趟會把中間的訊息補齊。
  上次取到距今超過 30 天（`MaxCatchUpDays`，對應 messages 的 30 天級距）不追：區間重設，執行輸出印「N 台裝置的狀態紀錄中斷超過 30 天，已自本次重新起算」，持續中的狀態由依現況對帳補上（§9）。
  只有該台取數成功才更新區間；重疊或相接時合併，較晚且不相接時以本次為新區間——只取到過去日（回填）時例外，既有區間不動，中間的洞由下一趟取到今天時接續補上。回填不接續。涵蓋紀錄超過 30 天沒更新等同不存在。
  區間時刻存成不帶時區的本地時間（與狀態列相同）。涵蓋紀錄讀不到（blob 損毀、資料庫暫時失敗）時視為沒有紀錄：不接續、不延續，取數與評估照常；寫回失敗只記錄，不讓已寫入的狀態列被判成取數失敗。
  要查哪些物件集中在 `StateChangeQueryObjects`。`filter_drel` 取涵蓋區間起點的最小級距（7days／30days／12months），
  用戶端區間過濾仍保留。每頁時間全部可解析、非遞增且早於「區間起點前一天」時提早停止。
- **擷取新鮮度**（`PrtgFreshnessStore`，blob `prtg_freshness`）：各類資料成功完成擷取時記時間、筆數與連續 0 筆次數；曾有資料、連續 3 次 0 筆判為可疑（`IsSuspicious`，PRTG 維護頁鏡像狀態、設定頁與健康告示 `prtgFreshness` 共用）。
  狀態變更不參與可疑判定：它記的是新增筆數，取數接續上次取到的位置，主機狀態平穩的日子新增本來就是 0；筆數與連續次數照記照顯示，漏抓的防線是依現況對帳（§9）與查詢未收斂即失敗。
- **PRTG 對大回應回 HTTP 200 空白 HTML**：`PrtgClient.GetJsonAsync` 遇到以 `<` 開頭的內容擲 `PrtgClientException`（含開頭 80 字）。
- 每個請求有 `PrtgTimeoutSeconds` 逾時，迴圈有上限並接受取消；記憶體有界（每 500 筆寫入一次、每批新 `DbContext`）。單一 sensor 失敗只影響它自己。
- **`historicdata` 解析**（`PrtgFetchService.ParseHistoricData`）：值取第一個 `value_raw`（主要頻道），缺失退回 `value_`／`value`；
  coverage 取 `coverage_raw ÷ 100`。**時間以 `datetime_raw`（UTC 的時段結束時刻）為準**；缺 `datetime_raw` 時改以顯示字串依服務主機地區設定推得，
  筆數另印；顯示字串與 `datetime_raw` 換算差 30 分鐘以上時警告「PRTG 帳號時區與服務主機不同」並計數（數值仍依 raw 落在正確小時）。
  狀態變更同樣以 `datetime_raw` 為準，缺值時的字串退路與丟列計數印在執行輸出。

### 3a. 觸發式數值取數

激進策略下夜間只對觸發主機取數，三重過濾：
1. 觸發主機＝當日 `risk_level` 高或中 ∪ PRTG 規則命中；
2. 經 `lf_prtg_host_map` 反查 device（該日或之前最近一日、往回 31 天，找不到時沿用之後最早一份），**只取 `ok`**；
3. device 上 type 命中 `PrtgSensorTypeWhitelist` 且未暫停的 sensor。

`PrtgValueFetchScope` 改變第 1 步的候選主機（判定收斂在 `PrtgValueFetchScope.SelectHosts`，夜間與回填共用）：

| 模式 | 候選主機 |
|---|---|
| `triggered`（預設） | 當日高／中風險 ∪ PRTG 規則命中 |
| `all-mapped` | 全部有 `ok` 對應的主機；激進且啟用時要求白名單非空（存檔擋、執行層 `EffectiveScope` 再退回 `triggered`） |
| `triggered-plus-list` | 觸發主機 ∪ `PrtgValueFetchExtraHosts`（名稱，執行時解析，對不到的列出並略過） |

- 不合法值退回 `triggered`；執行輸出與估算端點（`GET settings/prtg-fetch-scope/estimate`）印實際生效範圍。
- **與分析並行、採輪詢**：定期查已落地的分析結果取數，分析結束後再掃一次；`all-mapped` 首輪全部取完，該日沒有 `ok` 主機時出聲。
- 一律 hourly 聚合（`avg=3600`），絕不拉 raw。併發上限 `PrtgFetchConcurrency`（1–8，預設 2），夜間與回填共用；激進或回填時逾時建議 ≥120 秒。

### 3b. 取數策略與數值快照

| 項目 | `conservative`（預設） | `aggressive` |
|---|---|---|
| 快照間隔 | 15 分鐘 | 5 分鐘 |
| 夜間逐顆 `historicdata`（§3a） | 不執行，數值全由快照供應 | 執行，給觸發主機真平均 |

- 常數與判定在 `PrtgFetchStrategy`；不合法值退回保守。回填不受策略影響（永遠 `historicdata`）。切換策略不改既有列。

**快照服務**（`PrtgSnapshotHostedService`）：
- 每 60 秒檢查，依策略與退避間隔採樣；結構同步、回填與夜間 PRTG 階段執行中最多讓出一個採樣間隔。**先定目標再查**（`PrtgSnapshotTargetResolver`）：最近合格主機對應、有效主機、IP 排除與白名單決定精確 sensor 集合，
  監看政策的 sensor 清單非空時再縮圈。目標集合（含資源守門監看的 sensor 與 sensor 型別對照）每小時重算一次，型別白名單、守門設定（啟用、覆寫清單、PRTG 網址）、主機或 Sentinel 清單有變時下一輪立即重算，結構同步（不論成敗，以 `PrtgStructureSyncService.CompletionCount` 偵測）、範圍補抓與設定變更後也立即重算；目標集合與感測器型別對照是同一份讀取，整輪換算用同一份（`RequestScopeRefresh` 中途清快取不影響已解析的那一輪）；主機對應的變動最慢一小時反映。目標為空不發請求，也**不記成功**（不推進最近成功時間、不重設連續失敗、不寫新鮮度），略過原因寫「取數範圍為空：沒有已對應主機的白名單 sensor」。
- **有界查詢**：依 objid 排序，每批 100 顆（`filter_objid`，`count=batch+1` 為哨兵，`PrtgSnapshotCapacityResponseValidator` → `PrtgSnapshotResponseContract`），
  最多 3 批在途；一輪必須在一個採樣間隔內完成，否則已取得批次保留、該輪計失敗並說明涵蓋率偏低。建立連線逾時的批次先以一次性的新 client 重試一次（不動在途批次共用的 client），其餘單批失敗只記數，全部失敗才進退避。
  **client 存活範圍＝一次作業**：一輪快照或一次輪外範圍工作內的快照查詢、範圍補抓與狀態補抓佇列共用一個 client，作業結束（成功、失敗、取消、例外）與站台關閉時釋放，不跨輪重用——15 分鐘的輪距下池內連線早已回收；憑證錯誤的黏住因此只延續到該次作業結束。
  **回應契約**：回應含請求集合以外的 objid、不是 `sensors` 陣列、列缺 `status`／`lastcheck`、或為空，整批不收；回應是請求集合的**非空真子集**（PRTG 已刪除其中幾顆）時照收，
  整輪結束印「要求 N 顆、取回 M 顆，缺 K 顆」警告（只比對成功的批次），缺的 sensor 隨下次結構同步修正。
- **退避**：連續失敗每滿三次間隔加倍（上限 60 分鐘），成功即恢復；從最近一次嘗試起算。
- **待寫與重啟恢復**（`PrtgSnapshotJournal`，`DataRoot/pending/prtg-snapshot`）：每批追加 journal 段與固定 ID 待寫批次，SQL 提交後才確認。
  上限 20 萬列／64 MiB；本機待寫批次超過 30 日（`ReplayDays`）不再重播；不足或損壞時保留原資料並停止新採集。DB 批次鍵至少保留 32 日。
  **停擺的出口**（停止原因碼 `PrtgSnapshotJournalStopCodes`：`database-mismatch`、`source-changed`、`unavailable`）：資料庫識別不符（資料庫重建、還原或搬遷而待寫目錄還在）且完整性全過、沒有任何仍在 30 日期限內的樣本時，
  持有擁有權的工作者把整個待寫目錄**搬移**到 `pending/prtg-snapshot-archive/<時間>-database-mismatch/`（不刪除），以目前資料庫重新開始採集，寫 Warn 與稽核（`prtg_snapshot_journal_archive`）。
  有期限內樣本時維持停止，PRTG 維護頁鏡像狀態提供「封存舊待寫資料並重新開始」（`POST api/prtg-snapshot-diagnostics/archive-journal`，`Maintain`＋`ViewAll`；只對 `database-mismatch`、`source-changed` 開放，其他原因回 409），
  確認對話寫出會放棄的筆數、時間範圍與封存位置；不提供強制寫進目前資料庫。封存夾不自動清理，確認不需要重播後可手動刪除。
  `source-changed` 在兩種情況出現：執行中改了 PRTG 位址而記憶體還有樣本，以及重啟時待寫檔記載的來源位址指紋與目前設定不同且檔內有樣本（位址沒變則照舊沿用）。
  待寫檔發布新世代失敗（容量不足、寫入錯誤）時，只清除本次自己建立的世代目錄與暫存 manifest，不動其他世代；新世代指標切換成功後，世代目錄與 manifest 即為正式內容、不會被清除。
  **不再靜默**：待寫檔停止時診斷小時狀態為 `stopped`（目標數未知記 -1、顯示「未知」，不再顯示「無目標」）；系統健康 PRTG 快照卡在保守策略下「停止」立即警示、「目標非空卻超過 6 小時沒有成功取樣」（從啟動與最近成功取晚者起算）也警示，
  **取樣不足**也警示（狀態 `low-sampling`）：近 24 小時內，成功輪數低於期望的 75%（`LowSamplingRoundRatio`；成功輪數＝成功批次 ÷ ⌈目標數 ÷ 100⌉，期望＝每小時採樣輪數）、或沒有診斷紀錄的小時（行程不在，原因「站台未執行」）累計達 6 小時（`LowSamplingHoursThreshold`）；
  依策略預期的讓出（結構同步、回填、夜間 PRTG 階段）與 PRTG 擷取停用的小時不算，第一筆診斷紀錄之前的小時不算。這條與「最近成功時間」無關，站台重啟或歷史值補抓都遮不住。判定單一入口 `PrtgSnapshotAlert.Evaluate`；
  每批查詢失敗時把原因碼記進該小時診斷（`PrtgSnapshotFailureReasons.For`，由 `PrtgClientException.Kind` 與 `IsConnectPhase` 得出，一批記一次）：`prtg-connect-timeout`（建立連線逾時、重試後仍失敗）、`prtg-response-timeout`、`prtg-transport`、`prtg-http-status`、`prtg-credential`、`prtg-other`；
  建立連線逾時的批次重試成功時記 `prtg-connect-retried-ok`、寫一行 Warn，不算失敗也不當取樣不足的原因。PRTG 維護頁逐小時診斷的「原因」欄列出這些原因與次數（`GET api/prtg-snapshot-diagnostics` 的 `failures`）。
  最常見原因取不足小時的原因碼（排除 `prtg-connect-retried-ok`；沒有原因碼但嘗試批數多於成功批數記 `batch-failed`，顯示「查詢 PRTG 失敗（原因未分類）」；都沒有記「取樣輪數不足」），畫面以 `PrtgSnapshotAlert.ReasonLabel` 顯示白話說明、匯出保留原因碼；
  說明句 `LowSamplingText` 由系統健康 PRTG 快照卡與 PRTG 維護頁鏡像狀態的數值快照列共用，健康卡在取樣不足時改列最近 6 個不足的小時（成功／嘗試批數，沒有紀錄的小時寫「站台未執行」）；
  PRTG 維護頁頁首「啟用準備」多「數值快照」一項；夜間輸出改寫為「取數策略為保守，但數值快照已停止（原因：…），今晚沒有數值來源」並列為警告。
- 每輪通過前置條件後補抓「範圍內但鏡像沒有感測器」的裝置（每輪最多 50 台，§3c），守門覆寫清單中鏡像找不到的 sensor 所在裝置排最前。

**請求預算**（`PrtgRequestBudget.Shared`，全程序共用一個配額池；所有經 `PrtgClientFactory` 建立的 client 共用它，夜間取數、回填、快照、探測與守門的請求都受限）：
- `historicdata` 任一滾動 60 秒最多 5 次（一日約 7,200 次上限）；`table` 任一滾動 1 秒最多 2 次；所有 HTTP（含 `getpasshash.htm`）在途上限 4，快照最多佔 3 個、保留 1 個給其他工作。
- 等待 `historicdata` 配額不占滿在途名額，不阻塞仍有配額的 `table`。配額從請求實際送出時起算，送出後失敗也計入。
- 因此 `PrtgFetchConcurrency`（§7，1–8）超過 4 沒有額外效果；回填與 `all-mapped` 的數值取數受 `historicdata` 配額限制，預覽的配額時間下界即依此估算（§5）。

## 3c. 取數範圍

感測器鏡像、狀態變更、快照只處理取數範圍內的裝置；裝置鏡像維持全站（主機對應要用全部 IP）。

**範圍**＝`PrtgScopeDevices.Compute`（唯一出口）的聯集：
1. 最近一次主機對應（回看 30 天）中 `ok` 的裝置；
2. 與主機有關的 `conflict`：一 IP 多主機；
3. 人工對應表中目標主機啟用且未合併、**且裝置仍在裝置鏡像**的裝置；
4. 資源守門的裝置（§12）：Sentinel 與 PRTG 位址比對到的裝置、覆寫清單 sensor 所在裝置、corehealth sensor 所在裝置——守門啟用時入範圍；
   未啟用（或指定主機更新）時改列為「保留裝置」：不取數，但範圍外清除時保留其感測器鏡像，守門自動偵測才找得到。

範圍提供者是 `FetchDayAsync` 的必填參數，在裝置階段之後、感測器階段之前呼叫一次：夜間與手動同步共用 `PrtgHostMapper.ShouldRecompute` 判定，只在裝置階段成功更新時重算對應；回填用既有對應。

**取數目標一律與當前範圍取交集**：
- 不同步結構的路徑（回填）：sensor 清單讀鏡像，但只取所屬裝置在範圍內者（`EfPrtgStore.GetSensorTargets(scopeDeviceObjids)`，範圍參數必填）；範圍算不出來時不取任何數值。鏡像裡留著的範圍外 sensor 不發請求。
- 同日續補（`FetchPendingDevicesAsync`）：待補清單是上一趟留下的，續補前以 `PrtgScopeDevices.Compute` 現算範圍（範圍參數必填），清單與範圍取交集；範圍外的裝置不發請求、也不列為待補。範圍算不出來時整段不補、待補清單原樣保留。
- 續補的感測器、狀態變更兩階段各自隔離：某階段擲例外時該階段的待補裝置原樣保留、整趟標部分失敗，規則評估照常執行；使用者取消（例外為 OCE 且取消訊號已觸發）照常往外拋，HttpClient 逾時不算取消。

**人工對應的裝置不在鏡像**（PRTG 端已刪除該裝置）：不入範圍，執行輸出印「人工對應的裝置 #N 已不在 PRTG 鏡像，未納入取數範圍」，
否則 objid 永留範圍內，每晚查詢已刪裝置失敗、範圍外清除永不執行。維護頁人工對應清單在該列標「PRTG 已無此裝置」徽章（`missingInMirror`），由管理者刪除該筆對應。
裝置鏡像整張為空時人工對應暫不入範圍，下次結構同步成功即恢復。
目標主機已停用或不存在的人工對應另計一個筆數，同樣不入範圍。

**過期列清除**（判準：本趟沒被刷新到的列）：
- 裝置：裝置階段無例外、已收斂、寫入數 > 0 時，刪 `synced_at` 早於本趟起點的裝置（在重算對應之前）；本趟沒出現的超過鏡像一半時一台都不刪並警告。
- 感測器：範圍非空、階段無例外、寫入數 > 0 時刪未刷新的列。範圍內沒有任何對應成功的裝置時不清；本趟「查詢成功但回 0 顆」的裝置給一趟寬限（36 小時內刷新過的列先留）。
- 範圍外數值與狀態變更：`PrtgScopePurge.RunAfterStructureSync` 只在結構同步與對應全部成功、`CheckScope`（範圍非 null、非部分處理、監看裝置非空、裝置鏡像本趟更新）
  、`CheckMapping`（本趟主機對應成功的裝置數 > 0；為 0 時把原因寫進擋下原因，鏡像頁顯示）與 `CheckShrink`（已有基準且減少量不超過 `max(基準 × 30%, 50 台)`）都通過時才清。首次無基準等情況不自動清，由維護頁「監看範圍外資料」預覽後人工確認。
  資源守門所需的裝置與 sensor 不因數值範圍變小而被清。
  清除作業進行中，任何範圍寫入（來源、對應、排除、主機範圍）由 `PrtgScopePurgeBusyException` 擋下，API 回 409／`scope_purge_busy`。

**同步警告**（`PrtgSyncWarning`，同步仍算完成、只出聲，不改任何清除條件）：
- `sensors-all-empty`：範圍非空，感測器階段查詢全部成功（逐台模式無失敗裝置、全站分頁模式已收斂），卻沒有寫入任何感測器。感測器鏡像照舊不清除。
- `mapped-devices-purged`：裝置過期清除實際刪了裝置，且其中有在最近一次主機對應中是 `ok`（含人工對應）的裝置；訊息列前 3 台名稱。超過鏡像一半而觸發安全保險、一台都沒刪時不附。
警告進三處：`FetchDayAsync` 的 `PrtgFetchResult.Warnings`、同步結果狀態（`PrtgStructureSyncStatus.Warnings`，手動與夜間成功寫入的狀態都帶；`prtg-structure-sync/status` 的 `lastWarnings`，PRTG 維護頁在同步狀態下方以 warning 逐條列出）、夜間執行紀錄的重要紀錄（「PRTG 同步警告：…」）。
文字含 PRTG 回傳的裝置名稱，由 `PrtgSyncWarning.Create` 唯一截斷到 300 字再進任何欄位。健康整體狀態讀最近一次同步結果的警告（WEB-SPEC 系統健康頁），下一次同步沒有警告時隨狀態覆寫而消失。

範圍 ≤ 500 台（`PerDeviceSensorFetchLimit`）逐台查感測器，超過時全站分頁再濾。白天新進範圍的裝置由快照服務的範圍補抓帶進鏡像（§3b）。
「最後結構同步時間」取裝置表（`GetLatestStructureSyncedAt`）。

## 3d. 數值缺口自動補抓

PRTG 偶爾不回應時，事件類資料（結構、狀態變更）會在同日後續窗口或隔晚重取；數值不會。常駐服務 `PrtgValueGapFillHostedService` 在背景把數值缺口慢慢補回，不掛排程、不佔執行鎖。

- **什麼算缺口**（`PrtgValueGap.IsGap`，規劃與補抓後的「仍不足」共用）：一個「sensor × 日」，
  - 尚未全日結算：已結算小時中的可用小時數＋尚未結算的小時數 ＜ `PrtgValueAssessment.MinDailyUsableHours`（12，可用列定義見 §2）。今天確定湊不滿 12 就當天進清單，不必等隔天。
  - 全日結算後：可用小時數 ＜ `PrtgValueGap.SettledFillTargetHours`（20）。結算後補到 20 小時，不在剛過有效日門檻時停下。
  小時結束超過 1 小時才算已結算（`PrtgValueGap.SettleGrace`）。
- **範圍**：今天往前到趨勢評估實際使用的窗長（各類趨勢規則窗長的最大者，`PrtgTrendWindow.MaxWindowDays`，與管線同一份規則解析；沒有啟用的趨勢規則時 35 天），且不超過數值實際的保留期（`PrtgRetentionDays` 與 `RetentionDays` 取小）。
- **補哪些 sensor**：該日全部 `ok` 對應主機上、白名單型別內、未暫停的 sensor（`PrtgFullBackfillPlanBuilder.ResolveDay` 以全部已對應主機解析，與取數策略無關）。白名單為空不補。
- **順序與速率**：日期新的先，同日依 objid。每分鐘最多送 1 個 `historicdata` 請求，同時在途 1 個；不啟用呼叫內的暫停與補抓（§3a 的 15 秒起跳再試）。請求經 `PrtgClientFactory`，與其他 PRTG 請求共用配額（§3b）。站台啟動後第一次檢查在 1 分鐘後。
- **寫入範圍**：只寫入請求當下已結算的小時，進行中與未來的小時丟棄。覆蓋規則照 §2（空值不蓋 `ok`）。
- **每個缺口最多問兩次**（紀錄表 `lf_prtg_value_fill_attempts`，主鍵 sensor＋日）：詢問當下該日已全日結算，結果即終局；當日未結算時問過的，等該日全日結算後若仍是缺口可再問一次。結果三種：補完不再是缺口 `filled`、PRTG 成功回應但仍不足 `still_short`、請求被明確拒絕 `rejected`（`IsPermanentFailure`）。逾時、連線失敗、5xx、429、401、403 不寫紀錄。
- **停止回報的感測器**：最近連續 3 筆紀錄都是 `still_short` 且補抓後 0 小時，而這一天它一個可用小時都沒有，就不問這一天，計入「停止回報」。
- **不送請求的條件**：PRTG 未啟用或連線不齊（讀完設定即結束，不查資料表）；白名單為空；結構同步、手動回填、取數的 PRTG 階段、環境探測執行中（與快照服務共用 `PrtgRequestExclusion`）；資源守門判定忙碌（`PrtgResourceGuard.IsBusyAsync`，不等待）；退避中；沒有缺口。
- **退避**：請求可重試失敗、拒絕存取或其他失敗後，檢查間隔加倍（上限 60 分鐘），成功一次恢復 1 分鐘。401／403 顯示「PRTG 拒絕存取」。單次檢查的任何例外只算一次失敗，服務繼續。
- **清單**：每小時重掃整個範圍（取前 120 筆與缺口總數）；清單處理完就立刻重掃，待補數與「沒有缺口」反映現況。請求失敗沒有寫紀錄的缺口放回清單最後面：仍在清單內、不必等重掃，也不擋住其他缺口。未運作（未啟用、連線不齊、白名單為空）時丟掉上次掃描的結果，恢復後重新掃描。整窗掃描的規模數字與記憶體配置見 `docs/BACKLOG.md`「整窗掃描的短暫記憶體配置」。
- **多個行程**：站台重疊回收期間新舊兩個行程各自每分鐘 1 個請求；同一個 sensor 日同時寫紀錄時其一撞主鍵、算一次失敗進退避，寫入冪等、會自行恢復，不另做跨行程協調。
- **紀錄出口**：日期早於範圍的列每天第一次掃描時清除（範圍天數與掃描同一個 `PrtgValueGapScanner.WindowDays`）；保留期清除與範圍清除時連帶刪除（§3c）；`MinDailyUsableHours` 或 `SettledFillTargetHours` 任一改變時升級步驟清空整張表（`lf_blobs` 鍵 `prtg_value_fill_attempts_threshold`，內容「有效日門檻/補齊目標」如 `12/20`）。不進診斷資料傳輸（§10）。手動回填與指定主機補值不讀這張表。
- **看得到**：維護頁「鏡像狀態」頁籤的「數值缺口補抓」框（狀態與原因、待補 N、近 24 小時補回與確認無資料、停止回報數；待補超過 1,440 時建議改用歷史回填並給預估時數），排程作業診斷匯出同一組數字。可恢復的暫停連續 24 小時寫一筆 Warn；補完後可用小時反而變少寫 Warn。沒有開關：PRTG 啟用且連線齊備就運作。

## 4. 主機對應

結構同步後、規則評估與數值取數前執行，逐日寫入 `lf_prtg_host_map`（同日重跑覆寫當日列）。

| 情況 | 結果 |
|---|---|
| IP 命中恰好一台活躍主機 | 該 IP 底下**所有** device 都 `ok` 對到這台主機（同一台伺服器在 PRTG 常有 Ping、WMI、SNMP 多個 device） |
| IP 查無主機 | 逐台走名稱退路（下節）；仍對不到為 `unmatched` |
| 一個 IP 由多台主機共用 | 該 IP 底下每台 device 都 `conflict`，對到 HostId 最小者，Note 列其他候選 |
| device 沒有 IP | 走名稱退路；仍對不到不產生列，計入「略過（無 IP）」 |
| device 有人工對應（§4a） | `ok`，Note 標人工指定 |
| device 的 IP 在排除清單（§4b） | 不產生列，計入「略過（已排除）」；人工對應優先於排除 |
| 同 IP 已有另一台 device 被人工指定 | 不產生列，計入「略過（同 IP 已有人工指定 device）」 |

停用與已合併的主機不參與。**對應作業只讀主機主檔，絕不寫回。** 同 IP 只想認其中一台 device 時，對它做人工對應，其餘自動略過。

**名稱不一致提醒**：IP 對上的 device，若裝置名稱括號內或 host 欄的 DNS 名稱抽出的主機名沒有一個等於主檔短名，Note 記 `名稱不一致：…`（`PrtgHostMapper.NoteNameMismatchPrefix`），
提醒主機名稱可能已變更，不影響對應。名稱不一致提醒只採「明確帶主機名」的證據：不帶括號的裝置名稱是 PRTG 端自取的顯示名，不拿來比對；
這與下方「名稱退路」的候選規則不同（退路在名稱沒有括號時用整個名稱）。

**某日用哪一份對應**（整份對應的選法在 `EfPrtgStore.GetHostMapForDay`，逐 device 的選法在 `PrtgHostMapLookup.Select`，回看窗與往後沿用的規則相同，兩處須一起改）：
回看窗（`PrtgHostMapLookup.LookbackDays`＝31 天，含該日）內最晚的一份含 `ok` 列的對應；窗內沒有時往後沿用該日之後、今天（含）以前最早的一份含 `ok` 列的對應。全是 unmatched／conflict 的一份代表那次對應沒有成功，不被選中。
逐 device 版本只看該 device 自己的列、不過濾狀態，但只在含 `ok` 列的整份對應中選（`PrtgValueAssessment` 先以 `EfPrtgStore.GetOkHostMapDates` 排除失敗的整份對應）：單一 device 在成功的整份對應裡是 conflict／unmatched，是它的真實狀態，不是對應失敗。
觸發式取數（§3a）、回填（§5）與數值評估（§9b）共用這個窗與規則；執行輸出與逐日說明註明「沿用 YYYY-MM-DD 的主機對應」。
正式環境 IP 很少異動；代價是 IP 曾改配給別台主機時，那段舊資料會掛到現在的主機上。
（§3c 的取數範圍讀「最近一次」對應是另一條讀取：以今天為基準回看 30 天，不往後沿用。）

**對應規則升級**（`PrtgHostMapper.RuleVersion`，blob `prtg_host_map_rule_version`）：版本不符時，站台開始服務後在背景以本機裝置鏡像＋主機主檔重算今天的對應
（不連線 PRTG；重算要逐台解析 DNS 名稱，不放在啟動路徑），今天至少有一筆 `ok` 對應才刪除其他日期的舊對應並記下版本——
刪除一次一個日期、Serializable 交易、範圍異動槽檢查、刪後遞增對應資料版本，與保留期清除同一套保護。
鏡像沒有裝置、今天沒有任何主機對上、重算期間人工對應／IP 排除持續變動（範圍版本前後不一致，最多重算三次）或任何一步失敗時不刪、不記版本，下次啟動再試（`PrtgHostMapRefresher.TryApplyRuleUpgrade`）。
`PrtgEnabled` 關閉時不執行，之後啟用要等下次啟動。升級刪除舊對應後，校準（§11）的「狀態變更涵蓋天數」要從升級日重新累積。
校準（§11）刻意不沿用之後的對應：它以「那天已有對應」判斷 PRTG 資料當天確實在收；某日採哪份對應與規則歸戶同一個選法（只採含 ok 列的整份對應，`EfPrtgStore.FindOkHostMapDateOnOrBefore` 是 `GetHostMapForDay` 往回找的那一段），最新一份全是 unmatched 時採較早那份有效對應。

### 位址怎麼比對

1. **純語法層**（`PrtgAddress.Normalize`，對外名稱 `PrtgHostMapper.NormalizeIp`）：去空白、scheme、路徑、query、port（裸 IPv6 不誤拆）、IPv4 前導零，結果須為合法 IP。IPv4 只認完整四段十進位（全專案共用 `IpSyntax`）：`10.1`、`12345`、`0x7f.1` 這類簡寫不當成 IP（框架會把它們解成別的位址而錯對應），改走下面的名稱退路。
2. **解析層**（`PrtgAddressResolver`）：純語法層回 null 時，只有通過 `PrtgAddress.IsDnsCandidate` 的名稱才送 DNS（只查 IPv4、1 秒逾時可取消，
   Web 端的解析器是全站單例：成功快取 5 分鐘、DNS 查無（例外或零筆 IPv4）負快取 60 秒、逾時不快取（下一次立即重查），條目上限 1 萬筆（滿了先清過期條目，仍滿才不寫入新項），「同步結構與對應」開始時清空；夜間管線、探測、守門每趟自建，逐趟快取）。整串沒有字母、或第一段全數字且每段只含數字或佔位字 x（`10.2xx.x.x`）視為打壞的 IPv4，不送 DNS；IDN 不送。

device 分組鍵用解析層結果。IP 排除清單的儲存鍵是純語法值，device 側比對用解析後 IP。`lf_prtg_devices.Ip` 保存 PRTG 原始字串。

### 名稱退路（hostname）

只用來補「IP 完全沒對到」的主機：IP 查無主機或 device 沒有 IP 時，以 `PrtgHostnameCandidates.Extract` 的候選名稱比對啟用中主機的名稱（`ShortName`，去網域、不分大小寫）：
候選＝裝置名稱括號內的第一段非空字串（含「去掉開頭單一字母＋`-`」變體；兩個以上字母開頭如 `VM-` 不去）；**名稱完全沒有括號時用整個名稱**；
有括號但全是空括號時沒有名稱候選；再加 `host` 欄非 IP 的值。

| 情況 | 結果 |
|---|---|
| 恰好一台主機（可多台 device 命中同一台） | 全部 `ok`，Note `hostname` |
| 多台主機 | `conflict`，衝突清單標籤 `hostname-multi` |
| 命中的主機已有 IP 或人工對應的裝置 | 該 device 不屬於這台主機，落 `unmatched`（不列衝突） |

比對是純字串，不做 DNS。執行摘要另列「名稱退路 N」。

### 什麼時候會重算

夜間 PRTG 路徑與手動同步共用判定：只有裝置結構本趟成功更新（階段 1 無例外、已收斂、寫入數大於 0）才重算（夜間重算最新一天，§3c），沒更新就不產生新的一份對應、沿用最近一份有效對應（手動同步見 §5a）；人工對應或 IP 排除變更、主機主檔新增（有 IP）／IP 變更／停用／啟用／合併／解除合併
都重算今天（`PrtgHostMapRefresher`，PRTG 未啟用時零成本返回）。

### 4a. 人工對應（`lf_prtg_manual_map`）

管理者從維護頁「未對應主機」清單選一台主機，依名稱或 IP 搜尋裝置鏡像（`GET prtg-devices/search`，至少 2 字、最多 20 筆、IP 完全相同排最前）後指派；
衝突清單則在候選主機中挑一台。長期有效、不按日，每日自動對應優先採用它。
「未對應主機」（`GET prtg-unmapped-hosts`）＝啟用、未合併、最新對應中沒有 `ok` 的清單主機，附原因：衝突（一 IP 多主機）→ 沒有 IP → IP 已排除 → PRTG 查無；
與主機頁「PRTG 對應：未對應」篩選同一份判定。名稱不一致提醒另列（`GET prtg-name-mismatch`）。
有人工對應的 device 跳出 IP 分組；指定的主機已停用或不存在時回到自動判定並警告；刪除即恢復自動判定。新增、刪除、批次對應都寫稽核並帶 `expectedScopeRevision`，稽核記原主機的編號與名稱。

「目前對到哪台」＝人工對應（主機仍啟用才算）優先，其次最近一次對應。裝置搜尋的每一筆帶目前對應（`manual`／`auto`／`conflict`／`none`，衝突另帶共用該 IP 的主機台數）與同 IP、對得到主機的其他裝置；
衝突清單只在原本有對應時才多帶這兩項。兩個回應另帶一份靠名稱比對對到主機的裝置（`nameMatched`，沒有時不帶）。同 IP 以 `IPrtgAddressResolver` 判斷，只解析對得到主機的裝置與被查的裝置。
三個指派入口（依主機、衝突清單單筆、批次）在原本對得到主機的裝置會換主機或停止自動對應時先確認（`pages/prtg-assignment.js`）：指派到同一台也可能讓同 IP 的其他裝置停收；目標主機上靠名稱對到的裝置，即使 IP 不同也會停收。
對應版本整頁共用：指派、批次、移除與 IP 排除收到版本過期的 409 時重讀對應與版本，請使用者重新選，不自動重送。
送出的是使用者看到資料當時的版本：背景同步結束或按「重試」會先換掉頁面的版本，拿新版本送出就會蓋掉使用者沒看到的指派。
衝突清單在讀取前先問一次版本、和清單一起記下（`conflictsRevision`），清單上的單筆、批次與排除 IP 都送它；依主機指派在搜尋前先問一次；移除人工對應與 IP 排除送按下當時的版本，送出後到重讀完之前整張表停用，接著移除下一筆才會用到新版本。

### 4b. IP 排除（`lf_prtg_ip_excludes`）

排除粒度是 IP：該 IP 底下所有 device 都不產生對應列，因此不取數、不評規則。人工對應優先於排除；同 IP 有 device 被人工指定時其餘 device 略過。
三種略過原因在執行摘要分開列出（沒有也顯示 0）。新增與移除寫稽核（`prtg_ip_exclude_set`／`prtg_ip_exclude_delete`），寫入後同步重算當日對應。
主機詳情在主機 IP 被排除時明寫「此主機 IP 已排除 PRTG 對應」。

## 5. 歷史回填

手動離峰作業（PRTG 維護 → 歷史回填；排程作業頁看進度與停止），不掛排程，回填 `PrtgBackfillDays` 天（預設 30）的數值與狀態變更，不重跑結構同步。
與 §3d 自動補抓的分工：自動補抓只補「確定無效」的 sensor 日、每分鐘 1 個請求，適合偶發缺口；整天以上的大範圍中斷（維護頁「待補」超過 1,440）或要重問「確認無資料」的日子，用歷史回填，它不讀補抓紀錄、照常重取。

- **補哪些主機**（`PrtgValueFetchScope.BackfillScope`，預覽與 runner 共用；立即執行「一併補齊」的估算端點 `prtg-estimate` 只在保守策略呼叫，母體固定為最新對應的全部 `ok` 主機）：保守策略＝該日全部 `ok` 對應主機（「夜間數值取數對象」不適用）；
  激進策略依該設定。保守策略且 sensor 白名單為空時明確拒絕（`BackfillBlockedReason`），不退回觸發主機。
  立即執行確認框顯示「全部已對應主機 N 台、sensor M 顆、約 K 次查詢」，查詢次數達 2,000（暫定）時勾選預設不勾。
- **先預覽再確認**：預覽與正式 runner 共用逐日目標 resolver（上述範圍、各日高／中風險、往回 31 天的有效對應、白名單），列逐日主機與 sensor 數、
  historicdata 次數與配額時間下界。預覽綁定設定、範圍、日期與目標 fingerprint，五分鐘有效；start 須帶當次 PreviewId 與 Confirmed，漂移即拒絕。
- 狀態變更整趟只取一次（範圍在開始時以既有對應算一次），之後逐日做數值；單日失敗不中止。寫入有自然鍵去重，中斷後重跑不重複。
- 回填不做主機對應；某日的對應依 §4「某日用哪一份對應」取得（往回 31 天，找不到沿用之後最早一份），完全沒有任何對應才略過該日；全部略過時整趟為失敗。指定主機補值同一種取法。
- 啟動閘門：未啟用、連線不齊、探測執行中、鏡像沒有感測器、取數執行中、同步執行中、近（回填天數＋31）天沒有任何主機對應。
- 指定主機回填（維護頁「指定主機補值」）只補數值、不回填狀態、不補派歷史 finding。
- 可停止（`POST prtg-backfill/cancel`，寫稽核）；結果寫「已停止：完成 X／N 天」。回填寫入 `ok` 列，覆蓋同一小時的 `sampled`。
- **完成水位**（blob `prtg_backfill_watermark`，`PrtgBackfillWatermarkStore`）：全量回填某日每顆目標 sensor 都取到才記完成（該日沒有主機對應、無目標 sensor 時也記完成——
  指紋含對應，之後有了對應就不算完成），鍵為設定版本、監看範圍版本與該日目標指紋；任一不同或 7 天未更新即不採信。預覽帶 `completedDays`、
  `remainingHistoricRequests` 與逐日 `alreadyCompleted`，畫面顯示可略過天數、「全部重做」勾選（重新預覽後保留）與逐日「本次」欄；start 預設
  `resume=true` 只跑剩餘日，全部完成時拒絕空跑（未勾全部重做時前端直接停用啟動鈕）；「全部重做」（`resume=false`）清水位全跑。狀態變更區間仍整段取一次（冪等）；
  指定主機補值與接續回填不讀不寫水位。
- 建議回填避開排程窗口（預覽的配額時間下界可供估算）：夜間取數遇到回填執行中最多等 30 分鐘，之後與它同時查詢 PRTG（§5a）。

## 5a. 同步結構與對應（手動）

當場補齊鏡像並重算今天的對應：① 裝置結構；② 今天的主機對應與取數範圍；③ 範圍內感測器結構與狀態變更（不取數值）。

- 背景工作，狀態走 `GET prtg-structure-sync/status`；`POST prtg-structure-sync/cancel` 當場中斷進行中的那一頁，沒有執行中時回 409。
- 上次結果持久化在 blob `prtg_sync_status`；從未執行過時為 null（畫面「尚未同步」）。夜間結構同步全部成功時也寫（來源 `nightly`）。
- 沒拿到任何裝置就不做對應。**收斂但 PRTG 回 0 台裝置**（無階段失敗）判失敗，訊息「PRTG 回傳 0 台裝置，請檢查 PRTG 帳號權限與取數設定」，不做對應、不進範圍外清除；
  一般例外與取消同樣保存失敗狀態到 `prtg_sync_status`，`PrtgOperationScope` 的建構在 try 內，擲例外時仍會收尾、不會永遠停在執行中。前置條件：已啟用、有位址、認證齊。
  結構同步的作業範圍用 `ReadStructural` 柵欄（§1），儲存規則不會中止它。
- **與取數互斥**：取數執行中拒絕同步與回填；回填執行中拒絕同步。反方向由 Core 的 `IPrtgManualWorkGate`（`Running`＝None／StructureSync／Backfill，
  `WaitUntilIdleAsync` 回列舉）表達，Web 以 `PrtgManualWorkGate` 合成同步與回填兩個狀態（接續回填不算）：同步或全量／指定主機回填執行中時，
  取數開始的 PRTG 日路徑先等（phase `prtg-wait-sync`，執行輸出寫明等的是哪一種與開始時刻；`WaitUntilIdleAsync` 以呼叫端剛看到的種類為準，不重讀——同步在兩次讀取之間剛結束時不會誤判成回填）。等到的是**成功的同步**才跳過自己的結構同步
  （同步等待上限 90 分鐘）；等到回填結束照常同步；回填等到 30 分鐘上限仍在執行時與它同時進行並寫里程碑警告。
  立即執行 modal 在回填執行中多一行提示（docs/WEB-SPEC.md §9.10），不另開確認框。
- 入口：維護頁「鏡像狀態」頁籤與排程作業頁 PRTG 卡。啟用 `PrtgEnabled` 時不自動啟動。

## 6. 環境探測（probe）

維護頁「環境探測」頁籤提供兩種共用狀態與停止鈕的探測，結果只存在記憶體，可複製或下載（輸出可能含主機名、IP，分享前遮蔽）。
探測、回填與結構同步的逐行輸出共用同一份有界緩衝：保留開頭 1,500 行與最新 500 行，中間以一行標出略過行數；結束後保留同一份內容，下一趟開始時清空。
探測不檢查 `PrtgEnabled`。這是全站診斷：輸出包含不在主機清單內的裝置（§1 的例外之一，頁籤用途區明示）。

**完整環境探測**（唯讀、背景執行，標頭含 InformationalVersion）：版本；device／sensor 總數；sensor type 分布與內建分類；群組樹；
IP 覆蓋（IPv4／DNS 名稱／無法判定，截斷警告）；分頁語意一行結論（`start` 與 `sortby`）；兩來源頻道比對（見下）；
逐物件查詢驗證（9d-5：`id=<裝置>` 的 sensors 是否只回該裝置、messages 是否含下層感測器訊息）。遇空白 HTML 印「無法量測」並繼續。

**兩來源頻道比對**（步驟 8，不影響探測成敗）：站台 sensor type 白名單（空清單用出廠預設）每個型別挑一顆（優先狀態 Up），固定三個請求——頻道表（`objid,name,lastvalue,lastvalue_raw`）、
該 sensor 的 `lastvalue_raw`（快照的來源）、最近一個完整小時的 `historicdata`（夜間取數與缺口補抓取第一組 `value_raw`）。`PrtgChannelAgreement` 找出兩個值各自在容差內相符的頻道（相對差 ≤ 5%，暫定：一邊瞬時、一邊小時平均），判定四種之一：
「同一頻道」（兩邊各對到唯一一個且相同）；「不是同一頻道」（兩邊的候選沒有交集，一邊對到多個同值頻道也算）；「對不到頻道」（兩邊都有值但至少一邊沒有相符頻道，不當成一致；輸出提醒小時平均與瞬時值起伏大時可能因此對不到）；
「無法判定」（一邊沒有值——sensor 目前無值、或上一個整點小時的歷史沒有資料，可能是時區不同——或多個頻道同值而兩邊候選有交集）。環境沒有該型別的 sensor 時印「沒有可探測的 sensor」。
不是同一頻道或對不到的型別在最後彙總一行警示：這些型別的數值兩來源不可互換；無法判定不列入警示。步驟內的失敗只在主控台顯示 `PrtgFailureText.ForStatus` 的說明，原文寫入記錄檔。
每型別最多列 8 個頻道。只出聲，不改數值評估（單位可判仍只看型別語意對照，§9b）。

**站台對照**（環境探測成功後接著跑，唯讀，`PrtgProbeSiteCheck`；自身出錯不改探測成敗）：
- [S1] 取數範圍試算：範圍台數與四項組成、鏡像中範圍外幾顆（不代表必然清除，§3c）。
- [S2] 範圍內裝置逐台查詢實測（最多 3 台、6 次 `table.json`），估感測器與狀態變更階段秒數。
- [S3] 資源守門目標偵測（`PrtgResourceGuardTargets.Detect`，直接查 PRTG）：以位址命中、改以 Core Health 找到或找不到；命中裝置逐台對照取數範圍。

**回應格式**：步驟 1（版本與連線）收到不是 JSON 的回應（登入頁 HTML、純文字）一律判失敗並終止探測，訊息只說「回應不是預期格式」，不夾帶回應原文（可能含主機名或帳號）。

**小範圍資料流驗證**：取最近一份對應中 `ok` 且主機啟用、未合併的裝置（依 objid 排序前 20 台），在這些裝置的 sensor 中取第一顆未暫停、type 在白名單內的 sensor（白名單留空＝不限），
對昨天呼叫正式 `PrtgFetchService.FetchValuesForSensorsAsync` 並讀回；
本趟確實寫入且讀回至少一筆 `ok` 才通過。取數、同步或回填執行中拒絕啟動。

**數值資料就緒度卡**（`GET api/prtg/value-readiness`，Maintain 且非案件授與）：母體＝取數範圍內已對應、分類為 cpu／memory／disk／availability 的 sensor，
以 `PrtgValueReadiness.Compute`（28 日窗、最少 28 有效日）依 §9b 的原因分組計數；與每日管線執行輸出的就緒度行同一計算。

## 6a. 認證方式

由已儲存設定建立 client 的唯一入口是 `PrtgClientFactory.Create(settings)`；唯一例外是設定頁「測試連線」（用表單當下的值）。

| 模式 | 請求參數 | 適用 |
|---|---|---|
| `token`（預設） | `apitoken=<token>` | 新版 PRTG，可限唯讀、可單獨撤銷 |
| `password` | `username=&passhash=` | 舊版；系統保存密碼，第一次請求前呼叫 `getpasshash.htm` 換取 passhash（同實例只換一次） |
| `passhash` | `username=&passhash=` | 使用者自行提供 passhash；系統不保存密碼、不呼叫 `getpasshash.htm` |

- passhash 比照密碼加密、write-only。**憑證錯誤會黏住**（防帳號鎖定）：換取 passhash 遇 401/403／HTML 登入頁黏住；資料請求只在帳號類模式的 401 黏住（token 模式不黏）。黏住後同一個 client 的後續請求直接擲 `PrtgFailureKind.Credential` 例外、不再送出，分頁重試也不重試它；傳輸類失敗（連不上、逾時）與單一物件的 403 不黏。憑證密文解不開時連 client 都不建（見 §3 早退 `disabled`），所以不會用空憑證登入。
- 目前模式以外的舊密文（`SecretEntry.Retired`）用不到、畫面也清不掉，不計入金鑰探測與指紋修復；切回該模式時 `CredentialState` 才回報解不開。
- 憑證寫入依當前模式隔離。例外訊息不含 token、密碼、passhash（含 URL 編碼形式）。
- 回應判定：HTTP 200 但內文是空白「OK」頁 → `EmptyPage`（可重試，訊息說明是伺服器端放棄、請稍後再試）；其他 HTML（登入頁）→ `Other`，訊息指向位址或認證。回填、探測、結構同步的憑證不可用訊息由 `PrtgClientFactory.CredentialProblem` 單點產生，解不開與沒設定分開講。

## 7. 設定

全部存於 `SystemSettings`（DB）。

| 設定 | 預設 | 說明 |
|---|---|---|
| `PrtgEnabled` | false | 模組總開關 |
| `PrtgUrl` | — | core server 位址（http/https），啟用時必填 |
| `PrtgAuthMode` | `token` | `token`／`password`／`passhash`（§6a） |
| `PrtgApiTokenEnc`／`PrtgPasswordEnc`／`PrtgPasshashEnc` | — | 密文（AES-256-CBC），write-only |
| `PrtgUsername` | — | password 與 passhash 共用 |
| `PrtgIgnoreSslErrors` | false | 忽略憑證錯誤，每次建立連線記 Info（刻意設定的提醒，不計入趟次警告）；有填信任指紋時不生效，沒填時健康頁列為需要注意 |
| `PrtgTrustedCertificateSha256` | 空 | 信任的憑證指紋（SHA-256，存成大寫十六進位；可貼含冒號或空白的寫法）。有填時只接受指紋相符的憑證，不看憑證鏈與主機名稱；不符時連線失敗訊息指明指紋不符並附伺服器出示的指紋。判定在 `ServerCertificateTrust`；測試連線回傳伺服器出示的指紋（`presentedCertificateSha256`） |
| `PrtgTimeoutSeconds`／`PrtgFetchConcurrency`／`PrtgBackfillDays` | 60／2／30 | 單次逾時（5–600）、併發上限（1–8）、回填天數（1–365） |
| `PrtgRetentionDays` | 180 | 鏡像保留天數（規則見 DB-SPEC 保留策略） |
| `PrtgSensorTypeWhitelist` | 7 種 type | 要擷取數值的 type（留空＝不限）。出廠：`Ping`、`SNMP Disk Free`、`SNMP CPU Load`、`SNMP Memory` 與網卡、多碟可用空間等分析型 type；Traffic 不列入。只管數值取數與快照，不影響規則母體 |
| `PrtgSensorTypeCategoryOverrides` | 空 | 一行一筆 `type=分類[:語意]`（§2、§9b）。語意可用 `cpu-percent-used`、`memory-percent-free`、`disk-percent-free`、`ping-ms`。存檔以 `PrtgSensorTypeCategoryMap.ParseOverrides` 驗證；會連帶改變資源守門偵測 |
| `PrtgValueFetchScope`／`PrtgValueFetchExtraHosts` | `triggered`／空 | 激進策略夜間取數範圍與額外主機名稱（§3a） |
| `PrtgFetchStrategy` | `conservative` | §3b |
| `PrtgResourceGuardEnabled` | false | 資源守門總開關（§12） |
| `PrtgResourceGuardSensorObjids` | 空 | 受監看 sensor 清單；空＝夜間自動偵測並填入（§12） |
| `PrtgResourceGuardCpuPercent`／`MemoryFreePercent` | 85／10 | CPU 達此值、可用記憶體低於此值算緊張 |
| `PrtgResourceGuardCheckSeconds`／`PauseMinutes`／`Strikes`／`MaxPauseMinutes` | 60／5／2／120 | 檢查間隔、緊張後重檢等待、連續超標次數、單趟累計暫停上限 |

- 密文欄位留空＝沿用既有，清除需另勾；啟用時依模式驗證憑證「新存或既有」皆算有。
- 既有站台已儲存的白名單不會被出廠值改寫；需要 Ping 數值時自行加入。

### 操作介面

| 頁面 | 內容 |
|---|---|
| PRTG 維護頁 `/admin/prtg`（Maintain） | 頁首「啟用準備」七項與全部確認後的「最近一次排程驗收」（§13）。頁籤：連線／擷取參數（啟用開關與取數範圍；**監看範圍（可選縮圈）**是參數表單之後的收合卡，預設收合、記住展開）／鏡像狀態（同步結構與對應、對應清單、範圍外資料）／環境探測（含就緒度卡、校準匯出 §11、資料搬運 §10）／歷史回填（全量含完成水位 §5、指定主機補值）／使用效果（末尾含**通知處理狀態**）。每個頁籤開頭有固定三列的用途區：這頁做什麼／什麼時候來／不會做什麼（環境探測註明含不在主機清單內的裝置）。卡片細節見 docs/WEB-SPEC.md §9.9e |
| 設定頁「資源守門」頁籤 | 八個 `PrtgResourceGuard*` 欄位、「預覽／自動偵測並填入」、自動偵測日期註記（§12） |
| 排程作業頁 | 模組狀態、同步／回填進度與停止鈕、每日擷取進度軌；沒有啟動鈕 |

連線與參數的存檔走 `PUT settings/prtg`：欄位一律可空且「有送才更新」，跨欄位檢查用 effective 值（請求值 ?? 已存值），
一般設定與 PRTG 設定 PUT 都帶 `expectedRevision`，過期回 409。

### 監看政策（可選縮圈）

blob `prtg_monitoring_policy`（`PrtgMonitoringPolicyStore`），由維護頁「監看範圍（可選縮圈）」經 `api/prtg/monitoring` 維護（主機最多 10,000、sensor 最多 15,000；數字只在 `ScaleLimits`，讀取回應帶 `MaxHosts`／`MaxSensors` 給前端，`ScaleLimitsGuardTests` 守門）。範圍預覽每頁 100 筆，頁面位置上限 `ScaleLimits.MaxPreviewOffset`（30,000）：預覽回應帶 `maxOffset`，前端在有更多資料但下一頁會超過上限時停用「下一頁」並提示用篩選縮小範圍；直接以更大的位置請求回 400。兩份清單都空＝全部已對應主機與其 sensor。
- **主機清單有值**：每日管線本趟的主機範圍＝清單 ∩ 本趟要求的主機 ∩ 啟用、未合併且 `Source=netiq` 的主機（`PrtgDailyPipeline.SelectActivePilotHostIds`）；
  本機（local）來源主機與停用、合併的主機不在其中，全部被濾掉時範圍為空集合（本趟只處理 0 台）。縮圈後的範圍是 partial：不清感測器鏡像、不做範圍外清除（§3c）。
- **sensor 清單有值**：狀態型與數值型規則的評估母體、以及快照目標（§3b）只留清單內的 sensor；`silent` 是裝置層判定，不受限；觸發式數值取數（§3a）不依 sensor 清單縮圈。
- **柵欄**：政策的 blob 版本在 `Read()` 內（儲存政策會中止每日管線與完整環境探測）；長時間取值（回填、快照、資料流驗證）用 `ReadRawSemantic`，只比對兩份清單的內容雜湊（§1）。

## 8. API 端點

全部在 `/api/admin/settings` 之下，需 Maintain；全站對應、IP 排除、回填、搬運另需持有 `ViewAll`（docs/WEB-SPEC.md §7.1）：

| 端點 | 用途 |
|---|---|
| `POST prtg-test`、`PUT prtg` | 測試連線、PRTG 專屬設定 |
| `GET prtg-mirror` | 鏡像狀態、對應摘要、快照狀態（最近成功、生效間隔、連續失敗、退避、暫停原因） |
| `POST prtg-probe/start`、`POST prtg-probe/data-flow/start`、`GET prtg-probe/status`、`POST prtg-probe/cancel` | 環境探測與小範圍資料流驗證 |
| `GET prtg-backfill/preview`、`POST prtg-backfill/start`、`POST prtg-backfill/cancel`、`GET prtg-backfill/status` | 歷史回填（§5） |
| `POST prtg-structure-sync/start`、`POST prtg-structure-sync/cancel`、`GET prtg-structure-sync/status` | 同步結構與對應（§5a） |
| `GET／PUT／DELETE prtg-manual-map`、`prtg-ip-excludes` | 人工對應（§4a）、IP 排除（§4b） |
| `GET prtg-host-map?status=conflict&page=&pageSize=` | 衝突清單分頁（只接受 `conflict`）；衝突列帶 `conflictKind`（`multi-host`／`hostname-multi`） |
| `GET prtg-unmapped-hosts?page=&pageSize=&pinHostId=` | 未對應到 PRTG 的清單主機與原因（`no-ip`／`ip-excluded`／`conflict`／`not-in-prtg`，§4a）；全站可見者限定。`pinHostId`（選用）：該台在未對應集合內就排在整份清單最前面（第一頁第一筆），其餘順序與總數不變，不在集合內當沒給；主機頁「沒有對應 PRTG」徽章的跳轉用 |
| `GET prtg-name-mismatch` | IP 已對上但 PRTG 名稱與主機清單不同的主機（§4）；全站可見者限定 |
| `GET prtg-devices/search?q=` | 人工指派用的裝置搜尋（至少 2 字、最多 20 筆＋`hasMore`，每筆帶目前對應與同 IP 裝置，§4a）；全站可見者限定 |
| `GET prtg-estimate?days=&segment=` | 立即執行「一併補齊」的估算：`hosts`／`sensors`／`queries`／`minutes`／`large`／`blockedReason`（§5） |
| `GET prtg-resource-guard/preview[?forceAuto=]` | 守門 sensor 與當下值；`source`＝`override`／`live`／`mirror-fallback`／`auto`；帶 `autoDetectedAt` |
| `GET prtg-fetch-scope/estimate?scope=` | 取數範圍規模估算 |

同一前綴下另有：`POST prtg-backfill/selected/preview`、`POST prtg-backfill/selected/start`（指定主機補值，§5）、`POST prtg-scope-purge/confirm`、`GET prtg-scope-purge/jobs/{jobId}`（範圍外資料清除，§3c）、
`GET prtg-export`、`prtg-import-transfers`（§10）。其他前綴（皆 Maintain）：`api/prtg/value-readiness`（§6）、`api/prtg/effectiveness`（§11）、`api/prtg/monitoring`（監看範圍）、
`api/prtg/operations`（通知處理狀態：可見主機〔不含案件授與〕的緊急信通知意圖前 100 筆與各收件狀態，並附 `PrtgOperationScope` 版本號；不限 PRTG 來源；每筆通知附可見範圍內的主機名 `hostName`）、`api/prtg/risk-review`（待重評清單）、`api/prtg-snapshot-diagnostics`（快照診斷）；
主機詳情 `GET api/host-detail/{hostId}/prtg`（device、sensor 與數值資料狀態，§9b；可見性在 controller 檢查，案件授與回 403）。
連線失敗不是例外，回 `Success=false` 讓畫面就地顯示。

## 9. 狀態規則

正式每日路徑以 `PrtgRuleEvaluator` 讀 `lf_prtg_state_changes`（目標日前後一天）與感測器鏡像評估 `down`、`flapping`、`warning`、`silent`。
輸入一律經 `PrtgStateChangeWindow.ForDay`（每日管線與校準重放共用）。

**日初狀態延續**：窗口內沒有列的 sensor，取它在窗口之前的最後一筆狀態當成日初狀態，條件是該列**可信**（`PrtgStateCoverage.IsTrusted`：所屬裝置有涵蓋區間〔§3〕、列的時間不早於區間起點、且區間延伸到評估日結束；評估今天時延伸到評估時刻）。
涵蓋沒延伸到評估日代表中間可能漏了「已恢復」的訊息，不延續。延續的最後一筆每日只查一次；執行輸出印「{日} 其中 N 筆的狀態自前幾日延續」。
持續中的 Warning／Down 因此每天都會命中，下方跨日標註的「連續第 M 日」不會被沒有新訊息的日子打斷：跨日升級、持平降級與長期故障說明依這個連續日數成立；問題鍵為 `prtg:{規則}:{sensor}`，逐日相同，交辦續掛與靜音照常適用。

**依現況對帳**（`PrtgStateReconciler`，狀態變更取數成功的裝置在取數後執行）：時間軸可信的最後一筆與鏡像的目前狀態類別（Down／Warning／其他）不一致時，以鏡像同步時間補一筆 `observed` 列
（訊息「站台依 PRTG 當下狀態補上，不是 PRTG 的訊息紀錄」），時間軸從此自我修正。全新站台、新進範圍、涵蓋中斷、列被保留期清掉、PRTG 沒記下某次轉變都由這一條涵蓋；訊息比鏡像新的 sensor 不對帳；
本趟沒刷新的鏡像不採用。執行輸出印「依 PRTG 現況補上狀態 N 顆（Down、Warning、解除各幾顆）」；失敗只記錄，下一趟再對。
Down 的起點是 `observed` 列時，明細標「站台自 … 起觀測到，實際開始時間更早」：持續時間是下界。

Warning 與 Down 的持續時間一樣截到評估時刻（`asOf`）。
規則存在規則維護頁的 `prtg` 平台，**規則庫是執行期唯一真相**：門檻、分類、嚴重度、重大旗標、描述與知識庫取自命中的規則（`PrtgRuleCatalog` 只提供 seed 預設）。

### 內建規則（seed v11）

| Id | 代碼 | 適用分類 | 分類／嚴重度／重大 | 預設門檻 |
|---|---|---|---|---|
| `builtin-prtg-down` | down | 全部 | Service／High／否 | 60 分 |
| `builtin-prtg-down-availability` | down | availability | Service／High／是 | 30 分 |
| `builtin-prtg-down-hardware` | down | hardware | Hardware／High／否 | 60 分 |
| `builtin-prtg-flapping` | flapping | 全部 | Service／Medium／否 | 5 次往返 |
| `builtin-prtg-warning` | warning | 全部 | Resource／Medium／否 | 240 分 |
| `builtin-prtg-warning-disk` | warning | disk | Storage／High／否 | 240 分 |
| `builtin-prtg-warning-hardware` | warning | hardware | Hardware／High／否 | 120 分 |
| `builtin-prtg-silent` | silent | （不可指定） | Service／Medium／否 | 0 |
| `builtin-prtg-disk-free-trend` 等四條 | 數值趨勢 | 依代碼固定 | 見 §9a | 專用門檻，預設停用 |

- 語意：`down`＝目標日結束時點該 sensor 最後一筆狀態仍是 Down，且自連續 Down 區段的起點（跨日者從當日 00:00 起算）起持續達門檻——當日內已恢復為 Up 的不命中；`flapping`＝當日相鄰 Down→Up 次數達門檻；`warning`＝Warning 累計達門檻；
  `silent`＝device 的 availability sensor 全部 Up、其餘未暫停 sensor 全部 Unknown 或無狀態。
- 30 分與 120 分為暫定值，待校準（§11）。描述不嵌門檻數字。
- **母體**＝鏡像中未暫停的 sensor（即取數範圍內），不受數值白名單限制（白名單預設不含 Traffic 等，拿來過濾會讓 Ping Down 永遠命中不了）。
- **依分類挑規則**：分類相符的規則優先，沒有才用不限分類的；候選多條取 Id 字典序最小並警告一次。silent 不可指定分類（`RuleValidator` 把關）。
- `Down (Acknowledged)` 仍算 Down，finding 標「已於 PRTG 確認」，不降低風險或重大旗標；`Down (Partial)` 不算確認（`PrtgSensorStatuses.IsAcknowledged`）。
- 狀態字串是 PRTG 原值，一律前綴比對且不分大小寫（`PrtgSensorStatuses`）；`prev_status` 只有現況對帳補的觀測列有值（PRTG messages 不提供），沒有判定讀它，持續時間只靠同 sensor 依時間排序的相鄰列推導。
- 規則庫沒有啟用中的 PRTG 規則時輸出「規則庫尚無啟用中的 PRTG 規則」並跳過評估。新增或修改內建規則必須遞增 `KnownIssueSeed.Version`；
  seed 比對（`RuleImportPlanner.ContentEqualExceptEnabled`）涵蓋全部內容欄位，由反射測試守住。

### 跨日標註與升級

`PrtgCrossDay` 以 EventKey 為單位（不限主機）看當日之前 14 天加當日；數值趨勢 finding 不參與（趨勢本身已是跨日判定）。
歷史＝`lf_top_issues` 命中日（`GetPrtgFindingHitDates`，每批 500 個）∪ 本趟較舊日期；本趟評估過的日期只認本趟結果。
`N≥2` 時 Detail 加「近 14 日第 N 次，連續第 M 日」；`M≥3` 或 `N≥3` 嚴重度升一級（封頂 High）；`down` 且 `M≥14` 加「已連續 M 日，故障尚未恢復」。
常數在 `PrtgRuleCatalog`，暫定待校準。查詢失敗只警告、用本趟資料判定。

**持續 Warning 且數值持平時降一級**（`PrtgCrossDay` 的 `steady` 證據，由 `PrtgDailyPipeline.BuildSteadyEvidence` 以 `PrtgValueAssessment` 算好）：`warning` finding（不含 `ElevatesDayRisk`）連續 ≥ 7 日，且該 sensor 評估日往前 7 天內可用日 ≥ 4、
已用百分比（`PrtgValueAssessment.UsedPercent`）首尾差 ≤ 2 個百分點、最新值不在危險區（磁碟已用 < 90%、記憶體已用 < 95%）時，嚴重度降一級、不套跨日升級，說明補「已持續 M 日，數值持平（近 7 日已用 X%→Y%）」。
數值不足、最後一個可用日早於評估日前一天（數值已中斷）、未知單位、CPU／Ping、數值查詢失敗一律維持原行為；只影響當趟評估的 finding，歷史主機日不重算。每日 finding 計數多「持平降級 N 筆」，只算嚴重度真的降了的（規則嚴重度設成 Low 的 finding 持平時維持 Low、同樣不套跨日升級並補說明，但不計入）。常數在 `PrtgRuleCatalog`，暫定。

### 抑制

規則型與簽章型抑制在發佈登錄簿前依主機標記 `Suppressed`（`SuppressionFilter.MarkSuppressed`）。被抑制的 finding 仍追加，不拉風險、不進 AI prompt 的 PRTG 段。
**標記誤報**：PRTG 問題某日標為誤報後，同主機同簽章 30 日內再出現視同已處理（`PrtgFalsePositiveWindow`，狀態判定與排行共用）：
不進日／週摘要、排行算作已有結論（全部受影響主機都已有結論的問題不列入重點清單）；finding 照常寫入主機日；改回其他狀態即解除；30 日後再出現視為新問題。

### finding 如何進入既有全鏈

- 簽章：`LogName=PRTG`、`Source=PRTG:{代碼}`、`EventId=0`、`EventKey=prtg:{代碼}:{objid}`（不得含 `|`，長度 ≤255）。判定是否 PRTG 一律看 `LogName`（`PrtgFindingMapper.IsPrtg`）。
- `RuleId`＝命中規則；`SampleMessages[0]`＝Detail；簽章帶 `PrtgSensorCategory`；數值趨勢 finding 另帶 `PrtgTrendEvidence`（§9a）。`Magnitude` 不寫進 `Count`（恆 1）。
- 分類與嚴重度取自規則物件，不走 `KnownIssueCatalog.Classify`。
- **追加對象**：當日已有分析紀錄的主機就地追加（依 `EventKey` 去重）；沒有紀錄但有至少一筆未抑制 finding 時建立 **PRTG 獨立主機日**
  （`AnalysisLogSource.Prtg=3`，`log_source` 欄）。之後日誌分析寫入同一主機日時原地更新同一筆紀錄並併回 PRTG finding。
  缺日補跑、重跑、首次回望、週檢、趨勢歷史、執行監看、排程預覽與儀表板「已分析主機日」都排除 PRTG 獨立主機日。詳情已精簡的紀錄不追加。
- 該日 PRTG 評估完成時登錄簿標記 `MarkEvaluated`；工作流程的 PRTG 腿以此判定成功，否則為等待（`prtg-day-not-evaluated`）。
- **PRTG 腿適用性只有一份判定**（`DailyAnalysisRecord.PrtgApplicability()`，`CanSupplementWithPrtg` 由它導出）：詳情已清除或本機／未知來源＝不適用；
  PRTG 獨立主機日、NetIQ 嘗試狀態為空或成功＝適用；其餘（NetIQ 部分取得、待重查）＝等父紀錄。四個寫入入口共用：分析後處理、每日管線收尾、
  復原對帳、復原的現況判定（`HostDayWorkflowState.ExpectedParentDecidedPrtg`）。不適用記為停用＋`prtg-not-applicable`（主機日可整體完成，執行總表顯示「不適用」），
  等父紀錄記為等待＋`parent-not-eligible-for-prtg`；由父紀錄決定的腿（`PrtgDecidedByParent`）每日管線收尾不覆寫。
  父紀錄之後轉為適用（例：帳本把 NetIQ 嘗試狀態就地回寫為成功）時，後處理與復原把腿放回不帶原因、沒有嘗試時間的等待（`ReleaseParentDecidedPrtg`），交給每日評估或下一條的補回；全站停用 PRTG 時腿一律是不帶原因的停用。
  PRTG 腿成功表示該日評估完成，不表示 finding 已併進這筆紀錄：finding 只在發佈當下與紀錄寫入時併入當時適用的紀錄，之後才轉為適用的主機日不補併。
- **被重設的主機日由復原補回**（`PrtgTrackingBackfill`）：父紀錄未變動、帳本已是現況時，若 PRTG 腿適用且為等待、沒有失敗原因與嘗試時間、
  `DecisionVersion` > 1（或為 1 但案件計畫已結）、帳本靜置滿 30 分鐘、該日最新逐日統計為評估完成（success／partial／no_output 且不需重評），就把 PRTG 腿補為成功；
  案件計畫未結的，把當日問題的案件意圖記為略過（`tracking_reset`），不建案、不派工、不推進版本，所以不觸發補寄通知。復原每輪結果與記錄檔含 `backfilled` 筆數。
- 每日執行輸出一行 finding 計數（含已抑制、已於 PRTG 確認、跨日升級、長期 Down）與 PRTG 獨立主機日數。

### 跨來源佐證

PRTG finding 追加時判定（`PrtgCorroboration`），寫進 `CorrelationAlerts`／`CorrelationAlertRefs`，走關聯抑制。同主機日配對屬弱佐證，配對不提高風險：

| PatternId | 事件側 | PRTG 側（未抑制） |
|---|---|---|
| `prtg-storage-corroborated` | 儲存 I/O 訊號 | hardware 分類的 warning 或 down |
| `prtg-capacity-corroborated` | `srv` 2013 | disk 分類的 warning |
| `prtg-outage-corroborated` | Kernel-Power 41／EventLog 6008 | availability 分類的 down 或 flapping |

冪等；模式被抑制時文字進 `SuppressedCorrelationAlerts`。歷史弱佐證由 `PrtgRiskReviewHostedService` 背景分批修訂；只有該批有列的內容實際被改寫時才推進資料版本戳（只更新投影版本欄的批次不讓查詢快取失效）。

### 未回報主機的 PRTG 提示

主機清單的「未回報」主機（`HostAdminService.IsSilent`）只讀鏡像標出 PRTG 現況（`ok` 對應的全部 device、未暫停 sensor）：
`down`＝有 availability 時看它們、否則看全部，任一 Down（「PRTG 監測異常」）；`unknown`＝全部 Unknown 或無狀態（「PRTG 無資料」）；
`up`＝其餘（「PRTG 有回應，原因待查」）；`no-map`＝沒有 `ok` 對應（「沒有對應 PRTG」）。鏡像結構同步超過 2 天時加「（資料較舊）」。

### finding 對日風險與 AI 的影響

任一未抑制且帶 `ElevatesDayRisk`（seed 只有 availability 的 down）→ 高；任一未抑制且嚴重度 High（含跨日升級）→ 中；其餘不變（「資料不足」不產生 finding）。
只升不降（`RiskLevels.MoreSevere`），AI 回寫同樣只升不降；風險依據記為 `prtg:{代碼}`；由低升為非低時標記待補 AI 判讀。
AI prompt 的【PRTG 監控訊號】區塊只餵已判定、未抑制的 finding，每列「[嚴重度] 規則描述：Detail」，不餵原始數值。

### 追加時機與 finding 登錄簿

規則評估後把「哪台主機命中哪些 finding」按日期發佈到登錄簿（`PrtgFindingsRegistry`）。主機當日紀錄在評估前已落地的，由 PRTG 路徑發佈後掃一次補追加（並補呼叫案件掛接）；
評估後才落地的，由兩條分析寫入路徑在紀錄剛寫完時就地併入（排在案件掛接與執行摘要之前）。

- 登錄簿按日期保存，某日沒有發佈時該日拿到空清單；兩條路對同一主機日以 `AttachExclusive` 序列化並依 `EventKey` 去重。
- 發佈帶每台主機的關聯抑制集合，兩條追加路徑共用。
- 全部日期發佈完送一次 `prtg-findings-ready`（不是進度）；逐日前送 `prtg-date-range`。PRTG 停用、初始化失敗、規則評估失敗、規則庫無規則一律發佈空集合（`finally` 保底）。

## 9a. 數值趨勢規則

四條規則只抓**慢性惡化**；一夜之間的突發由 PRTG 自身告警經狀態規則（warning／down）處理。全部預設停用，門檻暫定待校準。

| 代碼 | 量測（§9b 語意） | 命中（暫定） |
|---|---|---|
| `disk_free_trend` | 磁碟可用 %（`disk-percent-free`） | 低水位 20%、穩健下降 ≥0.5 pt/日、下降日 ≥70%；目前高於低水位時預估 7 日內降到低水位（提前預警，仍要求 28 個有效日），已在低水位以下時預估 30 日內耗盡，兩種原因互斥 |
| `memory_used_trend` | 記憶體已用 %（`memory-percent-free` 轉向） | 35 日窗 ≥28 有效日；斜率 ≥0.3 pt/日；上升日 ≥70%；預估 7 日內 ≥90% |
| `cpu_load_trend` | CPU 已用 %（`cpu-percent-used`） | 同窗；斜率 ≥0.3 pt/日；上升日 ≥70%；近 7 日平均 ≥70% |
| `ping_latency_trend` | Ping 毫秒（`ping-ms`） | 同窗；近 7 日中位數 ≥ 前 28 日中位數 ×1.5 且 ≥50 ms；上升日 ≥60% |

- 判定：`PrtgDiskTrendEvaluator`（disk）與 `PrtgTrendEngine`（Theil–Sen 斜率、共用 `WorseningRatio`）；門檻型別 `PrtgDiskTrendThresholds`／`PrtgTrendThresholds`（`IsValid` 為合法範圍唯一出口）。
- 記憶體可用 % 在 `PrtgValueAssessment.EvaluateTrend` 轉成已用 %（100 − 值）——全專案只在這一處轉向。正式評估與草稿試算都經它。
- 解除與再發：最新有效日回到門檻安全側且斜率不再惡化即不命中；同一問題仍在與已處理後再發由既有簽章去重與處理狀態處理。
- **每日評估**（`PrtgDailyPipeline`）：只評估最新的已完成日、只讀已落盤資料，不等當趟取數、不呼叫 PRTG；候選依分類分頁（每頁 100 顆），
  每顆每日最多一筆 finding。每條規則印一行「{標籤}趨勢評估（日期）：N 顆，原因分組計數；新增 finding M 筆」，母體 0 印「無可評估 sensor」。
- **Detail 固定格式**（`PrtgTrendEvidence.Describe()`，唯一出口）：
  `{裝置}／{sensor}：{規則白話}；近 {N} 日有效 {M} 日；目前 {值}{單位}，每日 {斜率}{單位}；預估 {日期} 達 {門檻}{單位}；資料截至 {日}`；
  引擎沒給預估天數、或天數超過 `PrtgValueAssessment.MaxProjectionDays`（3,650）時「預估…」段改為「未預估到達 {門檻}{單位} 的日期」。
  簽章同時帶結構化 `PrtgTrendEvidence`（規則、窗口起訖、有效日、目前值、單位、斜率、門檻、預估日、來源 objid），詳情頁直接讀欄位，不解析文字。
- **啟用條件（後端強制）**：至少一顆對應有效、單位可判且達最少有效日、語意相符的 sensor；否則拒絕並指回環境探測的數值資料就緒度。匯入、儲存、啟用三處都檢查門檻與條件。
- **草稿試算**（規則頁，`RulesController` 的 `disk-trend-preview`）：四條共用同一個「完成日 × sensor」分頁骨架，判一列依規則選擇；只讀、不寫業務資料。
  結果列含就緒、排除原因、預期命中、目前值與單位，以及依目前抑制設定估計的抑制數。
- 時程：狀態型 finding 隔日第一次排程就有；趨勢型最早 28 個有效日後。

## 9b. 數值評估與就緒度

`PrtgValueAssessment` 是數值的唯一評估入口（每日管線、就緒度卡、規則啟用與試算、主機詳情共用）。只讀已落盤資料、每頁最多 100 顆。

**最新已完成日的對應退路**（`PrtgValueAssessment.ResolveHostMapRows`，管線與就緒度、規則試算共用同一份）：最新日的對應整天沒有 `ok` 列時（主檔暫時讀不到、整天寫成 unmatched），改用前一天為錨點的最近一份對應；最新日有 `ok` 列時，就緒度仍逐 device 沿用（當天缺列的 device 用它自己較早的對應）；過去日照 §4 規則。分頁評估時，每日管線與就緒度試算在分頁迴圈外以 `ResolveNewestHostMap` 解析一次再傳給每頁（`PrtgValueAssessment` 是長壽服務，不在實例內記憶）。四類數值趨勢（磁碟、記憶體、CPU、Ping）任一類評估失敗，整趟標部分失敗，當日說明寫「{類別}趨勢證據未完整；尚未完成風險判定。」——規則不存在、停用或沒有候選 sensor 不算失敗。

**數值可信＝三條件**：(1) 該日 sensor 所在裝置有 `ok` 或人工對應，且是評估日的同一台主機（過去日依 §4「某日用哪一份對應」，含往後沿用：`PrtgValueAssessment` 逐 device 以 `PrtgHostMapLookup.Select` 選對應，讀取窗上界延到今天，
第一份對應之前的日子沿用之後最早一份，回填的舊值因此能歸戶）；
(2) 該小時是可用列（§2）；(3) 單位可判。另加兩道合理性檢查：範圍外的小時不採用（值不合理）、近 7 個有效日每小時完全相同視為固定值。
每日代表值＝當日可用小時的平均，可用小時不足 12（`MinDailyUsableHours`）的日不列入。

**單位語意**（`PrtgValueSemantics`）：內建對照 `SNMP CPU Load`→`cpu-percent-used`、`SNMP Memory`→`memory-percent-free`、`SNMP Disk Free`→`disk-percent-free`、`Ping`→`ping-ms`；
`PrtgSensorTypeCategoryOverrides` 的 `type=分類:語意` 優先（`ParseSemanticOverrides`）。對照外一律「單位未知」。

**不足原因**（`PrtgValueReason`，中文標籤唯一出口 `PrtgValueReasonText.Label`）：就緒、有效日不足、品質不足、值不合理、固定值、單位未知、對應無效。
就緒度卡、規則頁試算與主機詳情對同一 sensor 顯示同一原因。主機詳情的「數值資料」欄：就緒為綠色徽章；有效日不足顯示「資料累積中 X／28 日」（灰色）；
其他原因為警示色；「資料不足」類不顯示為綠燈，也不產生 finding、不升風險。Maintain 另看到指向就緒度卡的連結，其他使用者不顯示設定入口。

## 10. 診斷資料傳輸（匯出／匯入）

維護頁提供唯讀診斷匯出與隔離匯入，用於在另一環境分析來源資料。匯入不覆寫正式 PRTG 表、規則、案件或通知。

- 匯出：區間 ≤366 天、HTTP 串流 JSON（V2，末尾 Manifest）、資料庫一致快照（SQL Server snapshot isolation／SQLite WAL，不滿足時拒絕）、keyset 分頁、128 MiB 額度（共用 256 MiB 帳本）。
- 匯入：`prtg-import-transfers` 持久工作、≤4 MiB 逐片傳送後串流驗證、雜湊一致才接受；綁定登入者與全站可見範圍；完成保留 7 天、放棄 1 天。舊 multipart `POST prtg-import` 回 410。
  稽核：完成驗證成功與放棄各寫一筆 `prtg_data_import`（明細只有搬運編號、宣告位元組數、分塊數、封包雜湊前 12 碼）；建立、已完成再呼叫完成、驗證失敗不寫。
- 匯出 V2 封套的陣列區段為 `Devices`、`Sensors`、`StateChanges`、`Values`、`HostMaps`、`ManualMaps`，另保留 `Timelines`、`SemanticEvidence`、`SemanticResults` 三個陣列以維持新舊匯入檔相容，內容一律為空陣列。
- 匯出不含 `Observations` 區段（`lf_prtg_observations` 已移除）；之前匯出的包仍帶此區段，匯入照驗欄位與筆數但不寫入任何地方。格式版本維持 2；
  **舊版站台匯不進新版匯出的包**（其驗證器要求該區段存在）。

## 11. 校準數值匯出與使用效果

`/admin/calibration`（頁面見 docs/WEB-SPEC.md §9.9f）回答四類資料量是否足夠並提供匯出；不是規則啟用閘門。狀態與匯出都需 `Maintain` 且持有 `ViewAll`（全站診斷，使用效果頁籤 `api/prtg/effectiveness` 同；缺 `ViewAll` 回 403，不依可見主機過濾）。
門檻是程式常數（`CalibrationConstants`），刻意不開設定。

| 項 | 單位 | 可用 | 充足 |
|---|---|---|---|
| PRTG 值型基線 | 有對應主機的白名單 sensor；某日涵蓋＝可用列 ≥12 | ≥N 台主機各涵蓋 ≥28 天（N＝有白名單 sensor 的已對應主機數與 10 取小，0 台判不足） | ≥N 台各 ≥56 天 |
| PRTG 規則門檻 | sensor-日 | 狀態變更涵蓋 ≥28 天且 down ≥30 筆 | ≥56 天且 down ≥100 筆 |
| 數值取得量級 | 天 | 近 30 天有數值 ≥14 天 | ≥28 |
| 殘留判定門檻 | 含登入失敗明細的主機日 | ≥200 且 ≥14 天 | ≥1000 且 ≥28 天 |

- 分母為零判「不足」；PRTG 未啟用或鏡像無 sensor 判「無法取得」；門檻校準逐規則代碼進行。可用判定內嵌在 EF 查詢投影；判定快取 10 分鐘，匯出前強制重算。
- 匯出檔：自描述 JSON（`FormatVersion` 6），`MagnitudeSemanticsVersion=3`、`FormalEvaluationScope=state-change-messages`；含值型基線（56 天逐日聚合）、
  感測器摘要、type 輪廓（24 小時曲線，資料庫端聚合）、規則門檻（逐日命中、以最低門檻重評的 magnitude 樣本與 P50／P90／P99、`CurrentRules`）、
  數值取得量級、殘留判定指標（不含帳號名稱，與正式判定共用 `ResidualCredentialDetector.EvaluateMetrics`）。`detail=summary` 只匯出摘要。
- 數值取得量級的每夜中位數欄位（`SensorsPerNightMedian`、`RowsPerNightMedian`）是小數：偶數晚數取中間兩值平均，外部讀取程式要以小數讀取。
  第 4 版新增：值型基線 `KeyMetrics` 的 `SnapshotLastSuccessAt`、`SnapshotConsecutiveFailures`、`SnapshotStopReason`、`SnapshotBackingOff`（讓匯出檔自己回答「快照為什麼沒資料」；`SnapshotStopReason` 是待寫檔停止碼，沒有停止時是快照目前的跳過原因）；殘留候選的 `RecurringGroupCount`、`RecurringGroupShare`（最大組以外跨日重現 ≥ 2 天的組數與其明細占比）；warning 樣本的 `ValueChange7d`（近 7 日已用百分比變化，算不到為 null）。舊欄位名稱與意義不變。
  第 5 版新增：殘留判定 `KeyMetrics` 的 `HistoryCoverageFrom`、`CandidatesExcludedByCapacity`、`CandidatesBeyondCountLimit`、`RecordsSkippedOversize`（見下一條）。
  第 6 版新增：值型基線 `KeyMetrics` 的 `SnapshotLowSamplingHours`、`SnapshotLowSamplingReason`（§3b 取樣不足，與健康頁同一判定）、`SiteProcessStartedAt`（目前行程啟動時刻）、`SiteDowntimeMinutes7d`（近 7 天站台停機分鐘，WEB-SPEC 系統健康「站台連續性」；讀不到站台連續性紀錄時為「—」，不與沒有停機的 0 混淆），
  以及 `SnapshotHours`：近 48 小時逐小時的快照診斷（目標數、嘗試、成功與略過批數、原因碼、有沒有診斷紀錄；成功輪數＝成功批數 ÷ 每輪批數），讓匯出檔自己回答「哪幾個小時、為什麼沒取到」。
- **殘留判定的容量規則**（其他校準項仍是超過上限就拒絕）：回看歷史由新到舊逐筆讀，只保留日期與明細的帳號／來源，到記憶體上限時在整日邊界停止，
  只保留最近的足夠資料量；`HistoryCoverageFrom` 寫實際納入的最早日期，回看窗超出它的候選不判定、計入 `CandidatesExcludedByCapacity`。
  候選先取中繼資料再逐頁讀內容，超過筆數上限的計入 `CandidatesBeyondCountLimit`；單筆內容超過上限只略過該筆（`RecordsSkippedOversize`），不讓整份失敗。
  判定狀態只以納入範圍計算（不判定、略過與超過筆數上限未取的都不算），說明另有一句白話寫明排除了什麼。
- 規則門檻重放的「現在」取自注入的時鐘（`StorageBackend.Clock`）：評估日是今天時，當日仍 Down 的持續分鐘只算到評估時刻（`PrtgRuleEvaluator.Evaluate` 的 `asOf`），不算到午夜；過去日照算到當日結束。每日管線不傳 `asOf`。
- 匯出閘門：四項皆達「可用」才解鎖，否則勾「仍要匯出」覆寫；兩者都寫稽核。

**使用效果**（維護頁頁籤，`PrtgEffectivenessService`）：期間內 PRTG finding 數、低涵蓋取樣小時、建立的案件與交辦、已回覆、已抑制、靜音 profile、
PRTG 獨立主機日、佐證主機日（低涵蓋取樣小時只算最新對應中 `ok` 裝置上的 sensor），以及按規則代碼分列的「標記誤報／已處理」（分母是已標記的 PRTG 問題；全部為 0 時顯示「尚無標記」）。各指標分母不同，不是轉換漏斗。

## 12. 資源守門

夜間批次同時對 NetIQ 與 PRTG 大量查詢；守門定期讀受監看 sensor 的即時值，資源緊張就暫停取數。設定見 §7，預設關閉。

### 受監看的 sensor

`PrtgResourceGuardSensorObjids` 非空時直接用它；判定只有一份（`PrtgResourceGuardTargets.Resolve`）：
1. 目標位址＝每台 `Sentinel.BaseUrl` 的 host ＋ `PrtgUrl` 的 host。
2. 找位址相同的 device，三段依序命中即停：來源位址解析成 IP 後比 device 純語法 IP → 主機名稱字面比對 → device 側 DNS（只對名稱型 device，整趟預算 20 次，`DeviceDnsBudget.Limit`，用盡時警告）。
3. PRTG 主機對不到時改找掛 `corehealth` sensor 的 device。
4. 取命中 device 底下未暫停、分類為 cpu／memory 的 sensor；PRTG 主機另加 corehealth。找不到時回空清單並警告。

資料來源抽象成 `IPrtgResourceGuardSource`：夜間批次讀鏡像（`PrtgMirrorGuardSource`），預覽與自動偵測直接查 PRTG（`PrtgLiveGuardSource`，裝置與感測器全量各一次，
筆數少於 `treesize` 時警告截斷）。預覽查不通時退回鏡像並標 `mirror-fallback`。

### 夜間自動偵測並填入

`PrtgResourceGuardAutoDetect.EnsureAsync` 在每日管線建立作業範圍**之前**執行（守門啟用時）：
- 清單為空，或清單等於上次自動偵測結果且其中有 sensor 已不在鏡像 → 以直接查 PRTG 的來源偵測（15 秒逾時）。
- 結果寫回清單（objid 遞增排序）並記 blob `prtg_resource_guard_autodetect`（`DetectedAt`、`Objids`）；人工填寫的清單（不等於 blob）一律不覆寫。
- 逾時或失敗印「自動偵測未完成（原因），本趟不守門，取數照常進行」、不改清單；結果為空印「自動偵測沒有找到守門目標」。
- 偵測到的目標直接換上本趟已建立的守門實例（`PrtgResourceGuard.ReplaceTargets`），當晚就守得到，不等鏡像補抓。
- 設定頁守門預覽回傳 `autoDetectedAt`（`PrtgResourceGuardAutoDetect.Describe`），清單上方顯示「自動偵測 yyyy-MM-dd」。「自動偵測並填入」鈕保留為手動入口（帶 `forceAuto=true`，結果寫回輸入框、需按儲存）。

### 判定方向

`cpu` 值 ≥ `PrtgResourceGuardCpuPercent` 算超標；`memory`（主通道多為可用 %）與 `corehealth` 值 ≤ `PrtgResourceGuardMemoryFreePercent` 算超標——方向相反。
狀態非 Up、值不是百分比、objid 查無、分類不符一律忽略（不判超標）。判定方向有專屬測試釘住。

### 閘門

每趟一個實例，插在 NetIQ 每批查詢前與 PRTG 每個 `historicdata` 與狀態變更逐台查詢前；本機分析、回填、探測、快照不受守門。
數值缺口補抓（§3d）另持有一個實例，每小時或守門設定（位址、認證方式、量測間隔、連續超標次數、兩個門檻、指定感測器）改變時重建，只用不等待的 `IsBusyAsync`：忙碌時那一分鐘不送請求；量測間隔、連續超標次數與「讀不到就放行」同一組設定與判定。量測本身是一次 `table.json` 讀值，不算進補抓每分鐘 1 個 `historicdata` 的上限，只在有待補缺口時才量。

- 未滿 `CheckSeconds` 直接放行；連續 `Strikes` 次超標才暫停 `PauseMinutes`；單趟累計超過 `MaxPauseMinutes` 放行並警告、該趟不再暫停。
- 併發時只有一個呼叫者讀值；取消穿透暫停；讀值失敗、對不到 sensor 一律放行並每趟警告一次。
- 進入／離開暫停寫 Milestone 與 `IRunConsole`；經 `IRunProgress` 送 `guard-paused`／`guard-resumed`（`ReportProgress` 內須排在 catch-all 之前），排程作業頁顯示「資源緊張，暫停中」。

## 13. 實機驗收劇本

程式測試不代表真實 PRTG 驗證；接上正式 PRTG 後依下表逐步確認，每步寫明看哪個畫面、正常長什麼樣、不正常去哪裡。
全部走完一次，PRTG 維護頁「啟用準備」七項皆確認、「最近一次排程驗收」三項皆為「已確認」，才算這個站台的 PRTG 整合可用。

| 步 | 做什麼 | 看哪裡 | 正常 | 不正常時 |
|---|---|---|---|---|
| 1 | 環境探測 → 完整環境探測 | 探測輸出 | 版本與 device／sensor 總數有值；9d-5 逐物件查詢驗證印「✓」；站台對照 [S1] 範圍台數合理、[S3] 守門目標找得到 | 「無法量測」或空白 HTML：先查 PRTG 位址與認證；[S1] 範圍外顆數過大：核對主機主檔 IP；9d-5 印「✗」：依 BACKLOG「取數範圍上線後待實機確認」第一條改 `StateChangeQueryObjects` 為逐感測器查詢 |
| 2 | 鏡像狀態 → 同步結構與對應 | 統計卡與主機對應摘要 | 「已對應主機」接近預期、「未對應主機」清單每台的原因可解釋（沒有 IP／IP 已排除／衝突／PRTG 查無）；同步狀態來源「手動」且成功 | 已對應 0 台：主機主檔 IP 與 device 位址對不上（§4）；PRTG 查無：在該列「指派 PRTG 裝置」搜尋後指派；衝突：在衝突清單指派或排除 IP；名稱不一致：確認主機名稱是否改過 |
| 3 | 排程作業 → 立即執行（回望 1 天） | 狀態卡 PRTG 軌、執行詳情 `[PRTG]` 行 | 三個同步階段有進度；「PRTG 規則評估完成」行存在並列出 finding 數與涉及主機數（站台正常時可為 0，不得缺行）；就緒度行有分組計數 | 「規則庫尚無啟用中的 PRTG 規則」：規則維護頁套用內建規則；「無主機對應可用」：回到第 2 步 |
| 4 | 同一趟結束後看 AI 卡 | 排程作業 AI 分析卡 | 待補歸零、上次執行正常結束；提示列沒有「取數執行中，最近兩天的待補要等…」殘留 | 待補列寫「0 件（AI 服務未設定）」：設定 AI 服務；待補不減：看 AI 執行紀錄的失敗原因 |
| 5 | 隔晚排程後 | 執行總表 PRTG 徽章、PRTG 卡「待補評估」 | 昨日徽章「成功」、待補評估為空 | 「部分失敗」／「失敗」：執行詳情找第一個 ✗；待補評估有日期：下一晚會自動補，連續出現就查該日原因 |
| 6 | 快照 | 鏡像狀態 → 快照最近 24 個完整小時（表的「品質達標列／目標」欄與驗收段同一個數） | 有目標的小時中 ≥75% 品質達標、最近一小時有成功 | 原因欄是「結構同步執行中，暫停快照」／回填執行中屬正常讓路；狀態連續「未達標」：看快照卡是否寫「已自動拉長間隔」 |
| 7 | 回頭看維護頁 | 啟用準備與最近一次排程驗收（段內「重新確認」重抓） | 七項已確認、三項已確認（AI 未設定時第二項為「不適用」） | 哪一項「待確認」就回到對應的步；「無法確認」是狀態讀取失敗，點「重試」；驗收的「進行中」等跑完，「待補」「未通過」回到對應的步 |
