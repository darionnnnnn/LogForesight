# 資料庫欄位級規格（DB-SPEC）

> 除非必要否則不要讀取 docs/archive/ 內容，避免浪費 token。
>
> 本文件是資料庫 schema 的現況欄位級定案：資料表設計、索引、保留策略、Web 查詢情境對應、
> Schema 升級機制。**業務資料走 SQL**（`Storage.Type` 為 `Sqlite`／`SqlServer` 二選一，
> 無檔案後端）；實際落地的 provider 架構（EF Core、`lf_blobs`/`lf_log_lines` 抽象）見
> WEB-SPEC.md §10.5。DB 選型與雙 DB 可移植規則不影響本文件任何已定案欄位。
> 起草緣起、JSONL→DB 切換期的過渡機制與已完成的前置準備事項，見
> docs/archive/HISTORY.md「資料庫與 Web 查詢／AI 問答規劃」段。

## 需求

1. **維護人員**：進入畫面即可選「自己負責的主機」＋日期區間＋風險層級＋風險類型做搜尋，
   查找自己主機的問題；**風險報告直接在畫面顯示**（現有 txt 全文照出）
2. **主管**：一眼看出目前有哪些風險類型、數量、緊急程度
3. **AI 問答為未來選項**：視屆時資源決定是否做；schema 保留設計但不圍繞它做任何取捨
4. 保留策略見下方「保留策略」一節（現況分六個保留期，非單一統一年限）
5. 現行雙後端為 SQLite 與 SQL Server
6. Web 是獨立的查詢應用，讀同一個 DB

## 雙 DB 可移植規則（SQLite／SQL Server）

| 規則 | 原因 |
|---|---|
| 資料表 `lf_`、索引 `ix_lf_` 前綴，識別字使用小寫 snake_case | 避免與同庫其他系統混淆；EF 模型與升級器共用命名 |
| 長文字與巢狀資料由應用層序列化，存入文字欄位 | 不讓查詢依賴單一資料庫的 JSON 函式 |
| 欄位長度與可空性在 EF 模型及寫入前共同把關 | SQLite 對字串長度較寬鬆，SQL Server 會拒絕超長值。`LfDbContext.SaveChanges`／`SaveChangesAsync` 統一處理：對 Added 與 Modified（只看實際被修改的屬性）實體，依 EF 模型的 `HasMaxLength` 把非鍵欄位截斷（欄位清單依實體型別快取，不逐筆反射，不產生額外資料庫指令）；截斷只有 `TextTruncation.SafeCut` 一個出口，切點落在代理對中間時少取一個字元。主鍵、索引（含唯一）與外鍵欄位由模型定義推導、不截斷（截斷會與別的鍵撞號或永遠對不上）：超長時該筆改為 Detached 不寫入並記警告，同批其他筆照常寫入；警告照常記 log：執行紀錄的常駐 target 只在記憶體內計數並入佇列，由背景執行緒寫庫，不在記 log 的執行緒上碰資料庫，所以呼叫端已開明確交易時記警告也不會互鎖。一般寫入路徑（`SaveChanges`）由模型統一截斷，上限只有 `LfDbContext` 的 `HasMaxLength` 一處來源。例外只有兩類：（1）不經 `SaveChanges` 的寫入逐處依模型長度截斷（`ColumnClamp.ClampFor`，上限取自模型、不寫字面值）——權限異動確認的確認人帳號（`ExecuteUpdate`）、交辦單續掛停止原因（`ExecuteUpdate`）、背景整併解析出的案件來源名稱（`ExecuteUpdate`）、首見日批次新增的來源名稱（原生 INSERT，逐筆降級的 `SaveChanges` 共用同一出口）；其餘繞過寫入只寫布林、數值、版本號、時間、程式固定值或不設上限的 JSON／文字欄，或在同長度欄位之間複製（升級器的首見日回補），不需截斷。（2）索引欄超長時整列不寫的代價高於截斷——問題列的 `TopIssueRow.SourceName`、風險事件的 `Source`、PRTG 裝置 `Ip` 與感測器 `SensorType`——這幾處先依模型截斷再入庫。資料搬運與遷移器（權限異動、處理狀態）都經 `SaveChanges` 寫入，由同一機制涵蓋：非鍵欄截斷後搬入，鍵／索引欄超長的那一列不搬並警告，遷移本身照常完成。`source_key` 由 `SourceKeyOf` 先截 255 再轉大寫，`issue_key` 超過上限則在上游就不寫並警告。簽章的 `Source`／`LogName` 在入口（`LogIssueSignature` 的 setter，所有建構與反序列化路徑都經過）就截到 255，問題鍵與來源鍵都由截斷後的值衍生。`ExecuteUpdate` 與原生 SQL 不經 `SaveChanges`，不在 `PrepareForSave` 涵蓋內，由上述逐處截斷負責（`BypassWriteTruncationTests` 逐處守門）。已知限制：SQLite 不強制長度，舊版寫入的列可能存有超過 255 字的來源，讀回時會在記憶體截斷，與新寫入的鍵一致 |
| 主鍵、分頁及日期查詢交給 EF Core；少數升級 DDL 分 provider 實作 | 兩個後端的 SQL 語法與索引管理不同 |
| 寫入多表時明訂交易邊界；SQL Server 的顯式交易由執行策略包住 | 避免部分寫入及重試策略與自開交易衝突 |
| 暫時性錯誤依資料庫錯誤碼判定、不看訊息文字 | `EfJsonBlobStore.IsTransient`（blob 寫入撞並發時短退避重試）沿著內層例外找：SQLite 主結果碼 5（BUSY）、6（LOCKED，延伸碼取低 8 位元）；SQL Server 的 `SqlException.Number` 屬死結 1205、鎖逾時 1222、命令逾時 -2、連線／傳輸中斷（-1、2、53、64、233、10053、10054、10060）或 Azure 暫時性失敗（40197、40501、40613、49918～49920）；另有樂觀並發衝突與首次寫入的唯一鍵競態。訊息含 busy／locked 字樣但錯誤碼不符不重試（`TransientErrorCodeTests`） |

## 資料表設計（欄位級）

**SQLite 連線層 PRAGMA**（`SqlitePragmaInterceptor`，每次連線開啟時設）：`cache_size` 每條連線 page cache 上限，預設 64 MB（`Storage:SqliteCacheSizeKb`，按需成長、非預先配置）；`mmap_size` 記憶體對映上限，預設 1 GB（`Storage:SqliteMmapSizeBytes`，走 OS 檔案快取、跨連線共享，0＝不用）；`temp_store=MEMORY`、`busy_timeout=5000`、`journal_mode` 依 `Storage:SqliteWal`。整個行程的原生堆軟上限 `Storage:SqliteSoftHeapLimitBytes`（`sqlite3_soft_heap_limit64`，預設不設）在 schema 確認後設一次。設定值不合法（cache ≤ 0、其餘為負）啟動即失敗並點名鍵；SqlServer 後端忽略這三鍵並警示。

**升級器連線**：SQLite 關閉連線池，`SchemaUpgrader.Upgrade` 整段維持一條開啟的連線（上百個「缺什麼補什麼」的檢查若各開一條連線，既有 DB 的啟動要 1 秒以上）；SQL Server 走連線池不受影響。schema 互斥鎖 SQL Server 用固定名稱，SQLite 依資料檔絕對路徑分名（`StorageBackend.BuildSchemaMutexName`），無法可靠正規化時退回固定名稱。

現況原則：本節只列目前 `LfDbContext`／`SchemaUpgrader` 實際建立或使用的實體表；整份 JSON
文件仍以 `lf_blobs` 一列保存，append-only JSONL 則以 `lf_log_lines` 逐行保存。早期設計中曾
預留的主機、使用者、類別彙總、深析、週體檢、完整問答與風險日處理歷程表，均不視為現行實體表。
欄位若尚未從 blob／content_json 抽出，文件以實際存放位置描述，不把設計草圖當成 DDL。

執行紀錄（`lf_log_lines` 的 `log_key='batch_runs'`）每列是一筆 `BatchRun` JSON，同一個 RunId 取最後一列。`Phases` 記各階段起訖：
`Key`（`RunTimingPhases`）、`StartedAt`、`FinishedAt`、`Outcome`（success／partial／failed／stopped／skipped）、`Note`；
頂層階段結束時追加一列，PRTG 子階段只隨結束列寫出。舊紀錄缺此欄（null），不從舊 log 推算。
`PrtgDays[].PendingSensorDevices`／`PendingMessageDevices`：該趟沒完成的裝置，同日下一趟只補這些（`null`＝舊紀錄未知）。`WindowInstanceStart`：排程趟所屬窗口實例的開始時刻，同一窗口續跑的趟數計數讀它。NetIQ 帳本（`netiq_hostday_attempt_*`）每個主機日只留最新一列，回執另帶 `TruncatedRuns`、`RetryRuns`、`RetryDay`、`CountedRunId` 累計自動重查次數（舊資料缺欄為 0）。

`PrtgDays[].SourceSynced`：該趟對這一天有完整的來源同步（或沿用同日另一趟），同日下一個窗口據此不重新同步；`SourceSyncedAt` 是來源同步實際發生的時刻，沿用趟沿用來源的值。舊紀錄缺欄為 false／null（docs/PRTG-SPEC.md §3）。

目前實體表清單：`lf_blobs`、`lf_log_lines`、`lf_daily_records`、`lf_top_issues`、
`lf_issue_handling`、`lf_issue_cases`、`lf_work_orders`、`lf_work_order_events`、
`lf_record_handling`、`lf_issue_first_seen`、`lf_risky_events`、`lf_permission_changes`、
`lf_reports`、`lf_prtg_devices`、`lf_prtg_sensors`、`lf_prtg_state_changes`、
`lf_prtg_values`、`lf_prtg_scope_purge_jobs`、`lf_prtg_sampled_batches`、`lf_prtg_value_fill_attempts`、`lf_prtg_host_map`、`lf_prtg_manual_map`、`lf_prtg_ip_excludes`、
`lf_prtg_transfer_sessions`、`lf_prtg_transfer_chunks`。

每張實體表的欄位區塊（偽 DDL，型別用本文件的通用寫法）都由 `DbSpecModelParityTests` 對 `LfDbContext` 的 EF 模型守門：
欄名、可空性必須一致，且每張表只能有一個區塊。

手寫建表語句（`SchemaUpgrader` 的 SQLite／SQL Server 兩套 `CREATE TABLE` 與 `AddColumnIfMissing` 補欄定義）對 EF 模型另有型別與長度對帳（`SchemaUpgraderTypeParityTests`）：SQL Server 比完整型別字串（含 `nvarchar(255)` 的長度、`bigint`、`datetime2`），SQLite 的字串欄一律是 `TEXT`、沒有長度，比儲存類別。欄名與可空性對帳見 `SchemaUpgraderModelParityTests`。

```
lf_log_lines                                         -- append-only 逐行 JSONL（稽核／執行／匯入／處理歷程等）
  seq            bigint PK IDENTITY                  -- 自增，即附加順序
  log_key        nvarchar(100) NOT NULL              -- 日誌來源（如 audit、handling_log）
  line           text NOT NULL                       -- 一行 JSON
  created_at     timestamp NULL                      -- 插入時間；補此欄之前寫入的列為 NULL
```

### 主機與授權（Web「只看自己負責的主機」的基礎）

```
lf_hosts、lf_users 不是現行實體表。
主機資料與使用者／群組／授權資料仍由 `lf_blobs` 的 `hosts`、`users`、`groups`、`permissions`
等 blob key 保存；主機的處理狀態、問題案件、交辦單與 PRTG 對應才分別落在下方列出的實體表。
```

授權模型：可見主機由群組授權矩陣、主機負責人、問題負責人、交辦單授與四條路徑聯集決定
（表與規則見 [WEB-SPEC.md](WEB-SPEC.md) §7.1、§10.1）；持有 `ViewAll` 能力者看全部。
**授權過濾在查詢層強制**（所有 Web API 的查詢都先 join 授權表），AI 問答的 context 組裝也走
同一條路——非管理員的問答不可能拿到別人主機的資料（見 AI 問答章節）。

### 每日分析（結構化風險資料——Web 儀表板與 AI 問答的主資料）

```
lf_daily_records                                     -- ↔ DailyAnalysisRecord
  record_id        bigint PK
  host_id          bigint NOT NULL                    -- 主機識別值；主機主檔在 lf_blobs，不設資料庫 FK
  host_name        nvarchar(255) NOT NULL             -- 未登記／跨來源比對時的現值
  record_date      date NOT NULL
  risk_level       nvarchar(10) NOT NULL          -- 高/中/低
  has_correlation  bool NOT NULL DEFAULT 0
  weekly_checkup_date date NULL
  content_json     text NOT NULL                      -- 整筆 DailyAnalysisRecord 的 JSON（摘要、重點速報 Brief、趨勢評估、行動建議、
                                                     -- 未檢查項目申報等都只在這裡）；詳情被精簡後為空字串
  original_risk_content_json text NULL               -- 歷史弱佐證重評前的原始判定 JSON（PrtgRiskProjectionStore 首次改寫時留存）
  write_revision   bigint NOT NULL DEFAULT 0          -- 併發權杖：SaveChanges 以原修訂比對並遞增
  risk_projection_version int NOT NULL DEFAULT 0      -- 歷史弱佐證重評已套用的投影版本；低於現行版本者待重評
  risk_review_status nvarchar(24) NOT NULL DEFAULT 'unchecked'
                                                     -- 重評狀態（unchecked／pending／unavailable／current／revised）
  created_at       timestamp NOT NULL
  detail_pruned    bool NOT NULL DEFAULT 0
  headline         text NOT NULL DEFAULT ''           -- AI 白話標題（↔ DailyAnalysisRecord.Headline，抽出欄）
  data_incomplete  bool NOT NULL DEFAULT 0
  security_log_available bool NULL                -- 三態：NULL=未嘗試
  error_count      int NOT NULL DEFAULT 0
  warning_count    int NOT NULL DEFAULT 0
  ai_analyzed      bool NOT NULL DEFAULT 0
  ai_pending       bool NOT NULL DEFAULT 0        -- NetIQ 搜尋與 AI 判讀
                                                  -- 脫鉤的第三態（統計已寫入、AI 段排隊中），
                                                  -- 與 ai_analyzed=false 是不同語意
  ai_degraded_attempts int NOT NULL DEFAULT 0     -- AI 回覆連續格式異常的次數（只存此欄，不進 content_json）；
                                                  -- 任何重標待補歸零，達 3 次放棄（ai_pending 轉 false、次數保持）
  log_source       smallint NOT NULL DEFAULT 0       -- 主機日來源：0 Unknown／1 Local／2 Netiq／3 Prtg（PRTG 獨立主機日，
                                                     -- 見 PRTG-SPEC §9）；缺日、重跑、趨勢歷史等日誌分析查詢排除 3
  extract_version  int NOT NULL DEFAULT 0            -- 抽出欄（headline/
                                                     -- data_incomplete/security_log_available/
                                                     -- error_count/warning_count/ai_analyzed/
                                                     -- ai_pending/log_source）的回填版本號（目前 3），0=舊列尚未回填、
                                                     -- 由 DailyRecordBackfiller 背景補齊（同
                                                     -- lf_top_issues 既有的回填機制）；ai_pending／ai_analyzed
                                                     -- 只在原版本 < 2 時以 JSON 校正，>= 2 以欄位為準
  -- 主鍵與查詢索引由現行 EF schema 建立；不宣稱 host_id＋日期是唯一鍵
```

```
lf_issue_first_seen                                  -- 問題的機房首見日
                                                     -- （不受查詢期間截斷，供呈現用；
                                                     -- 與 lf_top_issues.record_date 的
                                                     -- MIN 不同——那受查詢期間截斷，這張表
                                                     -- insert-if-absent、之後不論查哪個期間
                                                     -- 都不變）
  source_key     nvarchar(255) NOT NULL           -- Source 正規化大寫（collation-safety，
                                                   -- 同 host_name_key 慣例）
  event_id       int NOT NULL
  source_name    nvarchar(255) NOT NULL           -- 顯示用原始大小寫
  first_seen     date NOT NULL
  PK (source_key, event_id)
```

機房首見日的維護合併（`SchemaUpgrader.MergeIssueFirstSeenSeed`）是**增量**的：以
`lf_blobs` 的 `issue_first_seen_watermark`（`lf_top_issues` 的 `MAX(record_id)`）為界，
只掃新列補新組合、並在新列日期更早時修正既有組合（回補會寫入日期更早的新列）；
全表掃描的修正段只在初次回補跑一次，之後由 `issue_first_seen_full_done` 旗標擋掉。

`lf_issue_first_seen` 寫入時 insert-if-absent、已存在時只在新日期較早才更新：一個主機日以一道查詢取出已存在的鍵，
較早日期以條件式 UPDATE 合併、新鍵以多列 INSERT（每段 100 列）寫入，往返數不隨問題數成長。批次 INSERT 失敗（含並行寫入
撞唯一鍵）時整段降級為逐筆，撞鍵者改走條件式 UPDATE 補寫，某個鍵失敗只影響那個鍵，不是需要中止分析的錯誤——見
`EfAnalysisRecordStore.UpsertFirstSeen`。鍵刻意用 `(source_key, event_id)`，不含
`log_name`/`entry_type`：首見的語意是「這個問題」（依問題視角的分組鍵），不是某個完整
簽章第一次出現。

歷史資料的補齊由背景服務 `IssueFirstSeenSeedHostedService` 呼叫
`SchemaUpgrader.MergeIssueFirstSeenSeed`（自 `lf_top_issues` 合併）。**閘門是浮水印**：
以 `lf_top_issues` 目前的最大 `record_id` 存進 blob（鍵 `issue_first_seen_watermark`），
啟動時比對相同就整段跳過——來源鍵回填尚未完成時，兩段合併查詢以
`COALESCE(source_key, UPPER(source_name))` 作為來源鍵並依 `event_id` 分組；回填完成後直接
使用 `source_key`，`source_name` 只作舊列相容 fallback。這些查詢在需要補齊時仍可能是全表掃，
千萬列級環境下不能每次重啟都跑一遍。合併吃分析等級的 300 秒逾時
（不是前景的 60 秒），失敗每 30 分重試最多 3 次後停止，狀態經
`/api/health/detail` 申報並在三次失敗時反映為降級——補不完的症狀是老問題被
`PriorityScore` 當成 7 天內的新問題，畫面上完全看不出來，所以必須申報。

**`ai_pending`（`lf_daily_records` 真實欄位）**：統計已寫入、等待 AI 分析排程撿取的第三態
（與既有的 `ai_analyzed=false`＝「AI 判定不需要或已失敗」是不同語意，見
docs/DETECTION-SPEC.md「取數排程與 AI 服務」一節）。**讀取端一律以欄位為事實來源**——
ContentJson 內序列化的同名值僅為殘留，強制重新分析是整批 UPDATE 欄位、不重寫 ContentJson，
兩者短暫分岔是設計內行為，不得把 JSON 值當判定來源。`Append` 寫入、`AttachAiResult`
完成時清 false；複合索引 `IX_lf_daily_records_ai_pending_record_date (ai_pending, record_date)`
支援全域待補查詢（`QueryPendingAi`／`CountPendingAi`，`PendingAiQuery` 指定日期範圍與方向、排除 `detail_pruned`）。

**`ai_degraded_attempts`（`lf_daily_records` 真實欄位）**：AI 重試耗盡仍是格式異常（降級）的次數，
`DailyAnalysisRecord.AiDegradedAttempts` 標 `[JsonIgnore]`、由讀列時單點帶入。降級的主機日維持
`ai_analyzed=true`（AI 段跑過），`AttachAiResult` 在同一個交易內次數 +1、`ai_pending = 次數 < 3`，
標題寫「規則層結論＋（AI 摘要待補，第 N 次）」，達 3 次改寫「（AI 摘要已放棄：連續 3 次格式異常）」且不再列入待補；
摘要欄保留回覆原文。成功的 AI 結果不改次數。`MarkAllForAiRerun`（同一句 UPDATE）、PRTG 證據變動重標待補與
統計段 `Append` 重寫都把次數歸零。

欄位型別 `int NOT NULL DEFAULT 0`（SQLite 為 `INTEGER NOT NULL DEFAULT 0`），由 `SchemaUpgrader` 以 `AddColumnIfMissing` 補欄、既有列為 0，新建的 DB 由 `EnsureCreated` 直接建好；沒有索引（待補查詢走 `ai_pending` 複合索引，次數只在寫回與案例查詢時讀）。**只存資料列欄位**：`DailyAnalysisRecord.AiDegradedAttempts` 標 `[JsonIgnore]`，不進 `content_json`，讀列時由 `Deserialize(row)` 單點帶入，輕量清單投影也帶（前端徽章讀它）。診斷匯出的降級案例查詢（`QueryAiDegradedCases`）只讀抽出欄 `ai_degraded_attempts`、`ai_pending`、`headline`。

**`ContentJson`（`DailyRecordRow.ContentJson`）新增序列化欄位（詳見
docs/archive/FEEDBACK-12-PLAN.md §3.5/§4.2）**：
- `LogIssueSignature.EventKey`：問題簽章的第五個分組鍵欄位（Linux 事件命中規則時的規則 Id，
  Windows 事件恆空字串）。**已抽出成 `lf_top_issues.event_key` 欄**
  （處理狀態以完整簽章為鍵，`IssueSignatureKey` 需要它才組得回五段完整簽章、
  join 得到「這個問題有沒有結論」）。但**「依問題視角」的
  跨主機/跨日聚合鍵仍是 `(Source, EventId)`、不含 EventKey**——同 program 命中不同規則的
  Linux 問題仍會併成一組，這是有意識接受的 v1 限制，真的有 Linux 流量進來後再評估
  （見 docs/LINUX-RULES.md）。

- `LogIssueSignature.LoginFailureDetails`（`List<LoginFailureDetail>`，非登入失敗簽章為 null）：
  登入失敗（4625／4771／Linux ssh・sudo・su 認證失敗）的結構化明細，依
  (帳號, 來源, 登入類型, 失敗原因) 分組計數、依次數降冪封頂 50 組。
  **低風險日的精簡策略刻意保留此欄不清空**（`RecordStorageShaper.ForStorage` 會把
  `SampleMessages` 清空、`KeyDetails`／`KeyAccounts`／`KeyIps` 設為 null，但**不動這一欄**）
  ——殘留憑證的跨日確認要讀歷史紀錄的這個欄位，一併精簡掉就會靜默廢掉跨日確認制。
  **要動精簡策略前先看這一條。**
  精簡只動 `TopIssues` 內的範例訊息與帳號／IP 彙總；紀錄的頂層欄位全部保留，包含告警的結構化對應（`TrendAlertRefs`／`CorrelationAlertRefs`）
  與已抑制的告警（`SuppressedTrendAlerts`／`SuppressedCorrelationAlerts`）——告警被抑制的日子通常就是低風險日。
  `RecordStorageShaperTests` 以反射逐欄比對，fixture 的清單欄位必須放內容（空清單對空清單比不出漏複製）。
- `LogIssueSignature.KeyAccounts`／`KeyIps`（`List<string>?`，非 Security／RDP 頻道為 null）：
  與 `KeyDetails` 同一批訊息抽出的**完整**帳號集合與來源 IP 集合（去重保序、各封頂 200）。
  `KeyDetails` 是給人看的摘要（只列前 5 個加省略號），這兩欄才是資料契約——4740 帳號交叉
  比對讀 `KeyAccounts`、【暴力破解→RDP 得手】的 IP 交集讀 `KeyIps`；欄位為 null（舊 ContentJson）
  時才退回剖析 `KeyDetails`。**只用當日簽章比對，不讀歷史的這兩欄**，故低風險日精簡時
  與 `KeyDetails` 一併設 null（見上）。
- `LogIssueSignature.ResidualCredentialRetry`（bool）／`ResidualCredentialBasis`（string?）：
  疑似殘留憑證重試的判定結果與白話依據（見 docs/DETECTION-SPEC.md）。
  **只在 ContentJson，未抽出成 `lf_top_issues` 欄位**——因此無法用 SQL 篩「哪些日子有殘留判定」，
  需要時走詳情頁路徑。

**`AttachAiResult`（`IAnalysisRecordStore`）**：AI 段完成後覆寫暫代的 `ContentJson`
內容，比照既有 `AttachWeeklyCheckup` 的模式——**同時更新抽出欄 `risk_level`、`ai_pending`（成功時清 false；格式異常降級見 `ai_degraded_attempts`）、`ai_analyzed`**
（AI 有可能把程式判定的風險等級往上拉），只改 `ContentJson` 而漏改抽出欄會讓依 `risk_level`
篩選的查詢（清單頁、儀表板）看不到這筆紀錄升級後的真正風險——只寫進 JSON、抽出欄
停在舊值就是「抽出欄漂移」這類缺陷的典型形狀，寫入路徑因此固定放在同一處一起做。

```
lf_top_issues                                        -- LogIssueSignature 的**抽出子表**（不是一比一鏡像）：
                                                     -- 只抽出過濾／聚合需要的維度。趨勢數字、時段、
                                                     -- 樣本訊息、key_details、登入失敗明細一律**只存在**
                                                     -- lf_daily_records.content_json 的 DailyAnalysisRecord JSON。
                                                     -- 同時是**問題聚合的事實表**
                                                     -- （docs/archive/SCALE-ISSUE-FIRST-PLAN.md P4）：
                                                     -- 「這個問題影響幾台、跨哪段期間、出現幾天」
                                                     -- 由本表 GROUP BY 直接回答，不再把整段期間的
                                                     -- 紀錄撈回記憶體聚合。
  issue_id          bigint PK
  record_id         bigint FK → lf_daily_records NOT NULL
  host_id           bigint NOT NULL DEFAULT 0         -- 去正規化自父列，且映射為**存活主機**：
                                                     -- 直接用紀錄的 host_id 會讓合併過的機器
                                                     -- （墓碑列＋存活列）被算成兩台
  record_date       date NOT NULL                     -- 去正規化自父列（期間跨度／出現密度）
  log_name          nvarchar(255) NOT NULL DEFAULT ''
  source_name       nvarchar(255) NOT NULL            -- 原始顯示名稱；比對使用 source_key
  source_key        nvarchar(255) NULL                 -- SourceKeyOf 正規化鍵；舊列背景回填期間可為 NULL
  event_id          int NOT NULL
  entry_type        int NOT NULL DEFAULT 0            -- LogEntryType 的**整數值**（不是字串；值同 classic 列舉）
  event_key         nvarchar(255) NOT NULL DEFAULT '' -- 完整簽章第五段（
                                                     --   Linux 規則 Id，Windows 恆空字串；聚合鍵仍是
                                                     --   (source_name, event_id)，見 ContentJson 補充節）
  event_count       int NOT NULL                      -- 'count' 是保留字，改名
  category          nvarchar(20) NOT NULL             -- Storage/Hardware/Security/...
  severity_rank     int NOT NULL                      -- IssueSeverity 的**序數**（不是字串）
  elevates_day_risk bit NOT NULL DEFAULT 0            -- 「重大」旗標（排行清單的嚴重度維度）
  known_issue       nvarchar(max) NULL                -- 命中規則表時的中文說明（SQLite TEXT；
                                                     --   依問題視角的說明欄直接查此欄不解 JSON）
  source_observations_json text NULL                  -- 有界的來源證據 JSON（SourceEvidence）；舊列為 NULL
  source_observations_truncated bool NOT NULL DEFAULT 0 -- 來源證據是否因上限被截斷
```

```
lf_risky_events                                      -- 風險 log 暫存：每個主機日入選的原始風險事件（同主機日重跑時整日取代）
  id             bigint PK IDENTITY
  host_id        bigint NOT NULL                     -- 主機識別值，不設資料庫 FK
  date           date NOT NULL                       -- 事件所屬的主機日；原始事件保留期清理依這一欄
  log_name       nvarchar(255) NOT NULL              -- 事件記錄檔（Application／System／Security 等）
  source         nvarchar(255) NOT NULL              -- 事件來源（保留原始大小寫）
  source_key     nvarchar(255) NULL                  -- source 正規化大寫鍵；舊列在背景回填完成前為 NULL
  event_id       int NOT NULL
  entry_type     int NOT NULL                        -- LogEntryType 的整數值（值同 classic 列舉）
  event_time     timestamp NOT NULL                  -- 事件發生時間
  message        text NOT NULL                       -- 事件原文，截至 2000 字
  source_evidence_json text NULL                     -- 截斷訊息前擷取的有界來源證據 JSON；舊列為 NULL
  rule_id        nvarchar(100) NULL                  -- 命中規則的 Id；未命中規則（僅趨勢異常入庫）為 NULL
  created_at     timestamp NOT NULL                  -- 事件列建立時間
```

`lf_top_issues` 與 `lf_risky_events` 都有可空的 `source_key`；後者仍保留 `source` 作為舊列
相容路徑。兩表的 K 回填都由背景工作每批 500 列處理，`lf_risky_events` 在 top issues
回填與首見日重整完成後才開始，但兩條 readiness 不合併。

`IIssueAggregateQuery` 的就緒條件是 **top issues 的 `source_key` 回填完成 +
`lf_issue_first_seen` 舊鍵重整標記完成**；`IRiskyEventStore` 的就緒條件只有 **risky events
的 `source_key` 回填完成**。一條未就緒不阻塞另一條，也不可用另一條的完成狀態代替。
兩條正規化都使用 `WorkOrderIssueKey.SourceKeyOf`；原有 `IssueSignatureKey.For` 維持不變。
目前僅完成 SQLite 定向驗證，SQL Server 的 DDL、索引、NULL 語意、回填與兩條 readiness
切換仍需實機確認。

**趨勢與呈現欄不在本表**：`Trend`／`PreviousDayCount`／`HistoryDailyAverage`／`DaysSeen`／
`FirstSeen`／`LastSeen`／`DistinctMessageCount`／`SampleMessages`／`KeyDetails`／
`LoginFailureDetails` 皆由 `content_json` round-trip 保真，需要它們的查詢一律走詳情頁路徑
（`RecordDetailQueryService`），**不可假設 SQL 端取得**。

`lf_record_alerts`、`lf_record_categories` 不是現行實體表。趨勢告警、關聯告警與類別彙總
仍在 `lf_daily_records.content_json`，報表與問題查詢依現行 query service 從 JSON 與
`lf_top_issues` 組裝；不要依本文件舊草圖撰寫 DDL 或查詢這兩張表。

### 深入分析與每週體檢

`lf_deep_dive_analyses` 與 `lf_weekly_checkups` 不是現行實體表。深入分析內容與週體檢結果
留在現行的報告／每日紀錄 JSON 或其對應 blob；若要查詢，使用 WEB-SPEC 所列的現行 API，
不要新增這兩張表。

### 權限異動

```
lf_permission_changes                                -- ↔ PermissionChangeRecord ＋ 人工確認狀態（同一列）
  id                   bigint PK IDENTITY
  change_id            nvarchar(64) NOT NULL            -- GUID("N")，對外識別用；唯一性由下方索引保證（DDL 無 UNIQUE 子句）
  dedupe_key           nvarchar(max) NOT NULL           -- 主機|事件時間Ticks|EventId|告警文字
  dedupe_key_hash      nvarchar(64) NULL                -- dedupe_key 的 SHA-256 小寫十六進位（固定 64 字元）；升級前的既有列為 NULL，由背景回填補齊
  host_name            nvarchar(255) NOT NULL           -- 非正規化字串，不是 FK
  host_name_key        nvarchar(255) NOT NULL           -- 不分大小寫比對用的正規化鍵
  detected_at          datetime2 NOT NULL               -- 事件發生時間（排序與時間篩選用）
  created_at           datetime2 NOT NULL               -- 寫進資料庫的時間（保留期清理用）
  target               nvarchar(max) NOT NULL           -- 資料夾路徑或群組名稱（不得設長度上限：Windows 長路徑輕易超過 512，SQLite 測不出、SQL Server 會截斷）
  change_type          nvarchar(64) NOT NULL            -- 現行產生 9 個相異值（既有資料另可能有舊值「權限異動（彙總）」），對應類別見 DETECTION-SPEC「權限異動類別」
  category             nvarchar(64) NOT NULL            -- 類別 key，由 change_type/event_id 純函式推導
  is_privileged_target bit NOT NULL                     -- 加入特權群組＝高風險
  initiator_account    nvarchar(255) NULL               -- 操作者（NetIQ sun 或訊息 Subject 區段）
  target_account       nvarchar(255) NULL               -- 被異動的成員／目標帳號
  object_type          nvarchar(64) NULL                -- 4670 的物件類型（Token／File／Key…），決定類別分流與句型
  process_name         nvarchar(max) NULL               -- 4670 的處理程序名稱（完整路徑，不設長度上限同 target）
  covered_from         datetime2 NULL                   -- 彙總列涵蓋的首筆事件時間（逐則列與既有列為 NULL）
  covered_to           datetime2 NULL                   -- 彙總列涵蓋的末筆事件時間
  pair_count           int NULL                         -- 彙總列合併掉的成對數（AlertText 裡的數字是給人看的句子，不可拿來排序）
  before_value         nvarchar(max) NOT NULL
  after_value          nvarchar(max) NOT NULL
  alert_text           nvarchar(max) NOT NULL           -- 原始訊息前 500 字（清單與去重鍵用）
  raw_text             nvarchar(max) NULL               -- 原始事件訊息，入庫上限 8000 字（展開明細用；升級前寫入的列與彙總列為 NULL，不回填）
  source               nvarchar(64) NOT NULL            -- '本機監控' | 'NetIQ 事件'
  event_id             int NULL
  status               nvarchar(30) NOT NULL             -- 'pending' | 'authorized' | 'suspicious'（預設值由應用層填，DDL 無 DEFAULT 子句）
  confirmed_by         bigint NULL
  confirmed_by_account nvarchar(255) NULL
  confirmed_at         datetime2 NULL
  confirm_note         nvarchar(max) NULL

索引：change_id 唯一；(status, detected_at)；detected_at；(host_name_key, detected_at)；
      (category, status)；created_at；dedupe_key_hash（一般索引，不加唯一約束）
```

**確認狀態與異動同列，不另建表。** 三個理由：狀態要能在 SQL 端篩選；批次核准要能做成
單一 `UPDATE … WHERE change_id IN (…) AND status='pending'` 的原子操作；確認若存在獨立的
整份讀改寫容器，兩人同時確認會後寫覆蓋先寫，使用者收不到任何提示。

**`detected_at` 與 `created_at` 不可互相取代。** 排序與時間篩選用 `detected_at`；保留期清理
用 `created_at`。反例：NetIQ 重跑一個 100 天前的主機日，寫出的列 `detected_at` 是 100 天前、
`created_at` 是現在——依 `detected_at` 清理的話這批剛補出來的待辦會立刻消失。**不要改回去。**

**`dedupe_key` 不設長度上限、不直接建索引，另存固定長度雜湊 `dedupe_key_hash`。** 它由「主機名(≤255)｜Ticks(19)｜EventId｜
AlertText(≤503)」串成，最長約 790 字元：設成 `nvarchar(512)` 在 SQLite（TEXT 無長度）測不
出來，到 SQL Server 會變成寫入時「字串或二進位資料會被截斷」；而 SQL Server 非叢集索引鍵
上限 1700 bytes（850 個 nvarchar 字元），790 字元的鍵本來就不適合當索引鍵。
以它為條件的四個方法（`PermissionChangeStore` 的 `UpsertByDedupeKey`、`DeleteByDedupeKeys`、
`ExistsByDedupeKey`、`DeleteByDedupeKey`）改查 `dedupe_key_hash`：SHA-256 完整 32 bytes 的小寫十六進位（64 字元，
`PermissionChangeDedupeHash.Of` 是唯一計算出口），查詢命中雜湊後**仍比對原鍵**，所以不靠雜湊單獨判定相等（SQL Server 預設不分大小寫的定序下，
雜湊路徑比原鍵路徑嚴格：只差大小寫的告警文字視為不同筆，與記憶體內去重 `StringComparer.Ordinal` 一致）。
跨執行去重走 `GetDedupeKeysForHost`，以 `(host_name_key, detected_at)` 複合索引篩出該主機該批時間區間的列後才投影 `dedupe_key`，不受影響。

**雜湊欄的寫入與回填。**
- 寫入：所有寫入路徑（批次、彙總列 upsert、舊資料遷移）都經 `SaveChanges`，由 `LfDbContext.PrepareForSave` 在寫入點統一計算；新列不會是 NULL。
- 回填：`PermissionChangeDedupeBackfiller` 在背景（併入 `TopIssueBackfillHostedService` 的共用閘、重試與資料版本推進，與問題聚合回填互不阻擋）每批 500 列、每批一個交易補齊舊列，中斷後下次啟動接續；
  補到沒有 NULL 才寫版本化 blob `permission_changes_dedupe_hash_done` 並發布就緒旗標。
- 就緒閘門：`PermissionChangeDedupeBackfiller.Ready` 只升不降（`StorageBackend.PermissionChanges()` 建的 store 一律依它切換）。就緒前四個方法走原鍵比對（全表掃描、結果與就緒後相同），就緒後走雜湊索引。
  啟動快判 `TryFastReady` 先看完成標記，再以索引可 seek 的 `dedupe_key_hash IS NULL` EXISTS 判定，不 `Count()` 全表；標記存在即直接視為就緒、不掃資料列。

**升級路徑**：舊部署的資料在 log key `perm_changes`（JSONL）與 blob key `perm_confirms`，
由 `PermissionChangeMigrator` 背景搬移。它有**自己的**遷移狀態（blob key
`permission_change_migration`），刻意不併進 `HandlingBlobMigrator`——既有部署的處理狀態遷移
早已是 `Completed`，而 `Evaluate()` 對 `Completed` 直接短路，併進去就永遠不會執行。
遷移期間 `MigrationGateMiddleware` 擋下 `/api/permission-changes` 的非 GET 請求（GET 放行）。
重入保護是**逐筆比對 `change_id`**，不是「表裡有資料就整批跳過」——遷移閘門只擋得住 HTTP 寫入，
而背景排程的分析流程也會寫這張表，夜間分析先寫進一列就會讓整批舊資料被誤判成已搬而永久消失。
`HandlingBlobMigrator` 的三張表情況相同（`AnalysisOrchestrator` 讓夜間分析直接寫），同樣採
逐筆比對自然鍵。舊 log 與舊 blob **不刪**，保留為備份。

### 報告全文（人看的完整內容，與結構化資料並存的第二層）

```
lf_reports                                           -- 三種報告的全文
  report_id      bigint PK
  host_id        bigint NOT NULL                  -- 0＝主機當時尚未登記，改以 host_name 歸戶
  host_name      nvarchar(255) NOT NULL
  report_date    date NOT NULL                    -- 報告所屬日期（不是產生時間）
  kind           nvarchar(20) NOT NULL            -- 'daily_risk' | 'weekly_checkup' | 'permission'
  risk_level     nvarchar(10) NULL                -- daily_risk 才有
  categories     nvarchar(200) NULL               -- 儲存裝置+安全（類別串）
  file_name      nvarchar(255) NOT NULL           -- 顯示名稱與下載檔名
  content        text NOT NULL                    -- 報告全文
  created_at     timestamp NOT NULL               -- 產生時間；保留期清理依這一欄
  UNIQUE (host_id, host_name, report_date, kind)
```

**`host_id` 刻意不設 FK。** 主機登記失敗時它是 0（全站 `HostIdentity` 慣例是「host_id = 0 時
改以 host_name 歸戶」），設 FK 會讓當晚的報告寫入直接拋，把「報告寫不出來」升級成
「整趟分析失敗」。讀取端的比對規則同 `HostIdentity`：先比 `host_id`，只有列上是 0 的才退回
名稱比對——**查詢端自己是未登記主機（id 為 0）時必須也要求名稱相符**，否則會命中所有未登記
主機的報告而讀到別台的內容。

**唯一鍵含 `host_name`，且它就是 upsert 的判定鍵。** `host_id = 0` 是「尚未登記」的哨兵值而
不是一台主機，只用 `host_id` 會讓兩台都還沒登記成功的主機在同一天互相覆蓋。同一主機日重跑
（回補、重新分析）就地取代該列，不累積多份讓使用者猜哪份是現行的。

**`report_date` 與 `created_at` 不可互相取代。** 查詢與顯示用 `report_date`；保留期清理用
`created_at`——重跑 100 天前的主機日時，依 `report_date` 清理會讓剛補出來的報告立刻消失
（理由同 `lf_permission_changes`）。

**升級路徑**：舊部署的報告是 `{DataRoot}\export\` 底下的 txt，由 `ReportFileMigrator` 背景搬入
（自己的遷移狀態，blob key `report_file_migration`）。遷移**由分析紀錄驅動**而不是掃目錄：
升級前的寫入端都沒有帶主機識別，檔案全落在 export 根目錄，光看檔案無從得知它屬於哪一台主機，
掃目錄只能全部歸給本機、等於丟掉所有 NetIQ 主機的報告連結；紀錄的 `ReportFile` 存的是那筆
紀錄實際指向的路徑，照著它搬才歸得對。權限異動報告是唯一例外（路徑從未存下來，且只有本機
監控會產生，歸給本機是正確的）。重入保護是**逐筆比對自然鍵**，不是「表裡有資料就整批跳過」
——夜間分析也會寫這張表。舊檔**不刪**，保留為備份。

> 檔案時代的檔名碰撞（多台主機同日同風險同類別覆蓋成同一個檔）**不會被遷移「修好」**：
> 幾筆紀錄指向同一個檔就是同一份內容，遷移忠實保留升級前使用者看到的東西。
> 升級後新產生的報告不再碰撞。

風險報告在 DB 裡因此是**兩層**：
- **結構化層**（`lf_daily_records`＋`lf_top_issues`）：Web 篩選、統計、排序、餵 AI context 都用這層
- **全文層**（`lf_reports.content`）：使用者點開看完整報告時顯示，一字不差保留既有的 txt 版面

三種報告的 Web 入口：風險報告與體檢報告在分析紀錄詳情（可收合卡片），權限異動報告在
權限異動檢核頁的列展開內容（對話框）。三者共用同一個呈現元件，皆可複製／下載 txt／列印；
下載在前端組 Blob，**不新增任何後端存檔路徑**。

### AI 問答（⏸ 未來選項——視資源決定，僅保留設計）

AI 問答已降為未來選項（決策：先把報告顯示與查詢做好，問答視資源再議）。
下列兩張表**暫不建**；設計保留在此，屆時要做時 schema 不需重新討論。
其餘所有表的設計皆不依賴問答功能。

> **註**：站台的「詢問 AI」是**精簡版**對話（WEB-SPEC §9.12）——
> 以單頁或說明書為範圍、10 輪上限、**不寫入資料庫**（對話存在瀏覽器分頁，每輪送全量），因此不需要這兩張表。
> 本節設計對應的是跨日、存 DB、開 session 的完整問答，兩者是不同功能；完整版重啟時本設計依然適用。
> 精簡版已依本節「範例訊息以資料圍欄框住、system prompt 重申非指令」的 injection 預警實作。

`lf_qa_sessions`、`lf_qa_messages` 也不是現行實體表。現行 AI 對話存在瀏覽器分頁，
不在 DB 建 session/message 表。

### 索引

```
lf_daily_records:  (record_date)；(host_id, record_date)；(risk_level, record_date) — 可行動快照的日層級篩選；(extract_version) — 回填掃描；(ai_pending, record_date) — 全域待補查詢；(ai_pending, detail_pruned) `IX_lf_daily_records_ai_pending_pruned` — 待補筆數的覆蓋索引；(log_source, record_date) `IX_lf_daily_src_date` — 排除 PRTG 獨立主機日；(risk_projection_version, record_id) `IX_lf_daily_risk_projection` — 歷史弱佐證重評的待辦掃描
lf_issue_first_seen: PK(source_key, event_id)
lf_top_issues:     (record_id)；(source_key, event_id, record_date) — 來源問題聚合；(category)
                   (event_id, source_name) — 舊相容路徑的跨主機查詢
                   (record_date, source_name, event_id)；(host_id, record_date) — 問題聚合
                   (event_id, record_date) — 問題彙總「event_id IN + 日期範圍」的等值前導索引
lf_risky_events:   (host_id, date, source_key, event_id) — 風險事件依主機／日期／問題查詢；
                   (host_id, date, source, event_id) — AI 對話查詢形狀；(date) — 原始事件保留期清理
lf_blobs:          PK(blob_key)
lf_log_lines:      PK(seq)；(log_key, seq)；(log_key, created_at) — append-only JSONL
lf_issue_handling: UNIQUE(host_name_key, record_date, issue_key)；(host_name_key, record_date)；(case_id)；
                   (issue_key, updated_at) — 取問題最近一筆處理說明

lf_issue_cases:    (host_name_key, issue_key, closed_at)；(handler_id, closed_at)；
                   (work_order_id, closed_at)；(source_key, event_id, closed_at) — 依問題查案件；
                   (day_sync_pending) — 逐日同步作業撿件
lf_work_orders:    (handler_id, closed_at)；(source_key, event_id, closed_at)；
                   部分唯一 (handler_id, source_key, event_id) WHERE closed_at IS NULL AND source_key IS NOT NULL
lf_work_order_events: (work_order_id, created_at)
lf_record_handling: UNIQUE(host_name_key, record_date)；(handler_id)；(status)
lf_reports:        UNIQUE(host_id, host_name, report_date, kind)；(created_at) — 保留期清理
lf_permission_changes: 見上方定義區塊（不在此重列，避免兩份索引清單各自演化）
lf_prtg_manual_map: PK(device_objid)；(host_id) — 人工主機對應（長期有效，不列入保留期清理）
lf_prtg_ip_excludes: PK(ip) — IP 排除清單（該 IP 底下的 device 不做主機對應、不取數；長期有效，不列入保留期清理）

lf_prtg_devices:      (ip)
lf_prtg_sensors:      (device_objid)；(sensor_type)
lf_prtg_state_changes: (sensor_objid, changed_at)；(sensor_objid, id) — 範圍清除分批；(created_at)；
                      (changed_at) — 不帶 sensor 條件的時間區間查詢（`SchemaUpgrader` 補建，不在 EF 模型）
lf_prtg_values:       UNIQUE(sensor_objid, period_start)；(sensor_objid, id) — 範圍清除分批；(created_at)；
                      (period_start) — 同上（`SchemaUpgrader` 補建，不在 EF 模型）
lf_prtg_sampled_batches: PK(batch_id)；(created_at) — sampled 整批提交的重試冪等識別；與數值同交易寫入
lf_prtg_value_fill_attempts: PK(sensor_objid, day)
lf_prtg_host_map:     PK(map_date, device_objid)；(created_at)
lf_prtg_scope_purge_jobs: PK(job_id)；(status, updated_at_utc)；部分唯一 (active_owner) WHERE active_owner IS NOT NULL — 跨程序唯一執行槽
lf_prtg_transfer_sessions: PK(transfer_id)；(state, transfer_id)；(state, active_write_until_utc)；(state, updated_at_utc, transfer_id) — 清理掃描
lf_prtg_transfer_chunks: PK(transfer_id, ordinal)
```

`lf_prtg_values (period_start)` 與 `lf_prtg_state_changes (changed_at)` 是單欄索引，**不是**上面兩個
複合索引的重複：複合索引的前導欄是 `sensor_objid`，而鏡像頁摘要的 `Max(period_start)`／
`Max(changed_at)`、校準與風險判定的區間取數都不帶 sensor 條件，吃不到前導欄、只能全表掃描。
代價誠實寫在這裡：這兩張表是夜間批次大量寫入，各多一個索引就多一份寫入維護成本；
取捨是「夜間批次多付一點、白天使用者查詢快很多」。

> **升級注意事項**：這兩張表是全站資料量最大的一塊（數十萬列起跳），首次升級建立這兩個索引
> 會拖長站台啟動時間（SQLite）或在 SQL Server 端鎖表。**不要在夜間排程窗口內升級**，
> 否則建索引與批次寫入會互相卡住。

### 刪除指定主機日（舊日重新分析用）

`IAnalysisRecordStore.DeleteDays(IReadOnlyCollection<DateTime> dates)`：刪除該 store 擁有者主機
（`OwnedRows` 範圍）在指定日期上的分析紀錄，回傳刪除的主列筆數。規則更新後重新分析舊日子時，
在寫入新結果前呼叫（見 [WEB-SPEC.md](WEB-SPEC.md) §10.9）。

- **交易式單日取代**：重跑覆蓋既有日期一律用 `IAnalysisRecordStore.ReplaceDay(record)`——刪該日舊列（範圍同上）與寫新列在同一個交易內（包在 execution strategy 裡，SQLite 與 SQL Server 同一份程式），寫入擲例外時舊資料原封不動；持有該主機日鎖，寫入修訂號與 `Append` 同語意。NetIQ 路徑與本機路徑都走它；覆蓋既有日期的呼叫端只呼叫 `ReplaceDay`，不拆成 `DeleteDays` 加 `Append`。
- **刪除範圍**：`lf_daily_records` 主列＋`lf_top_issues` 子列。類別彙總／告警／深入分析目前寫在
  `content_json` 內（尚未各自成表），隨主列一併消失；`lf_risky_events` 每日寫入本就是 `ReplaceDay`，
  重跑時自然覆蓋，不需另刪。
- **不觸碰**：`lf_issue_handling`／`lf_record_handling`／`lf_issue_cases`／`lf_issue_first_seen`。
  處理狀態的鍵是 `(host_name_key, record_date, issue_key)`，不掛在 `record_id` 上，所以刪列重跑後
  同一個問題會自動接回既有結論。
- **實作形狀比照 `Prune`**：只撈 `record_id` 不載入實體（`content_json` 每列數 KB）、
  **顯式先刪子表再刪主表**（不依賴 FK cascade——是否生效取決於 provider 與連線設定，
  兩後端不保證一致）、以 `PruneBatchSize` 分批。
- **冪等**：日期不存在、集合為空、集合含重複日期都不擲例外，回傳實際刪除數。
- **對首見日的影響**：`lf_issue_first_seen` 的鍵是 `(source_key, event_id)`，不含主機也不含 `record_id`，
  因此刪列重跑不會使它失去資料。重跑舊日時以**該舊日期**做 upsert：既有列只在該日期更早時被往前更新
  （`UPDATE … WHERE first_seen > {date}`，只會變早、不會變晚），新規則首次命中的 `(source, event_id)`
  則以該舊日期建立。換言之首見日反映的是「機房裡最早看到這個事件的日子」，重跑不會把它推遲。
  完整重算入口仍未開放（見 BACKLOG）。
- **無交易保護以外的限制**：刪除的兩步（子列、主列）包在同一個交易內；但「刪除＋重新寫入」整體
  不是單一交易——重跑途中進程被強制中止，該主機日可能只剩缺日狀態，由下次執行以缺日回補補回。

### 保留策略

保留期**不是單一年限**，而是依資料性質分成六個（另有 `InitialHistoryDays` 決定首次回補幾天，
與保留期同受 90 天下限約束，但它不刪資料）：

| 設定（`SystemSettings`） | 預設 | 適用對象 |
|---|---|---|
| `RetentionDays` | 180 | 分析紀錄與其附屬狀態：`lf_daily_records`／`lf_top_issues`／`lf_issue_handling`／`lf_record_handling`／`lf_issue_cases`（僅已結案；處理人判定的不處理類、未取消、`blocks_redispatch` 不為 false，且同主機同問題沒有較新的已結案未取消案件者保留，它是「不再打擾」閘門的依據；已依 30 天解除的不處理案件（`DismissalRelease`）照一般已結案案件清除，判定見 [WEB-SPEC.md](WEB-SPEC.md)「不再打擾 30 天解除」）／`lf_work_orders`（僅已結案，事件 `lf_work_order_events` 隨單刪；進行中的單永不清） |
| `RawEventRetentionDays` | 120 | 原始事件內容：`lf_daily_records.content_json`（風險日詳情的原始樣本訊息，**只清內容、整列保留**）與 `lf_risky_events`（風險 log 暫存）——兩者刪的都是原始事件文字，舊版的 `DetailRetentionDays`／`RiskyEventRetentionDays` 兩鍵已合併，升級時自動取兩舊值較小者遷移 |
| `AuditRetentionDays` | 730 | 稽核類：`audit`、**`handling_log`（處理歷程）**、`lf_permission_changes`（依 `created_at`，含 `raw_text` 原始訊息全文，見其定義區塊） |
| `RunLogRetentionDays` | 120 | 執行歷程：`batch_runs`／`batch_run_logs`／`import_logs` |
| `ReportRetentionDays` | 180 | 報告全文：`lf_reports`（風險報告／體檢報告／權限異動報告），依 `created_at` 判定。**不可大於 `RetentionDays`**（前後端皆驗證，讀取端另取小）：報告全文存在資料庫，而超過 `RetentionDays` 之後對應的分析紀錄已被清除，那些報告在 Web 上不再有任何入口可點開，留著只是佔空間 |
| `PrtgRetentionDays` | 180 | PRTG 鏡像資料：`lf_prtg_values`／`lf_prtg_sampled_batches`／`lf_prtg_state_changes`／`lf_prtg_host_map`，依 `created_at` 判定；`lf_prtg_value_fill_attempts` 依 `day` 判定（同一截止日），另由補抓服務每天依補抓範圍清除範圍外的列（docs/PRTG-SPEC.md §3d）。**不可大於 `RetentionDays`**（寫入時驗證，讀取端 `RuntimeSettingsResolver` 另取小）。`lf_prtg_devices`／`lf_prtg_sensors` 是結構鏡像，不依保留期清，但同步成功後會刪除本趟沒刷新到的列，且 sensors 只含取數範圍內裝置（PRTG-SPEC §3c）；`lf_prtg_manual_map` 是人工指定的對應結果、`lf_prtg_ip_excludes` 是人工指定的排除範圍，兩者長期有效，**不清** |

七個天數的**下限一律 90 天**（`SystemSettings.MinRetentionDays`），寫入時驗證；
`RetentionDays`／`RunLogRetentionDays`／`AuditRetentionDays` 讀取端不 clamp，既有部署存過的
較短天數照舊生效。三個帶「不可大於 `RetentionDays`」上限的例外（`RawEventRetentionDays`／
`ReportRetentionDays`／`PrtgRetentionDays`）在讀取端（`RuntimeSettingsResolver`）另行收斂：
合法值與 `RetentionDays` 取小；超出範圍的值回退為「內建預設與 `RetentionDays` 取小」——
只回退不收斂的話，預設值本身就可能大於調短後的 `RetentionDays`，反而違反上限。

**各段獨立執行**：`RetentionPruner.Run` 把清除分成歷史紀錄、紀錄詳情、執行歷程與匯入紀錄、稽核紀錄、NetIQ 最新取數狀態、權限異動紀錄、風險 log 暫存、處理狀態與處理歷程、報告全文、PRTG 鏡像資料、AI 診斷傾印檔十一段，
每段各自包在失敗邊界內，一段擲例外只記那一段，其餘照常執行。回傳 `RetentionRunResult.FailedSegments`：分析執行的「保留期清除」階段在有段失敗時標為部分失敗（階段說明列段名），全部成功才標成功。
結果同時寫進 `retention_state` blob：`lastRunDate` 只在全部成功時更新，有段失敗時不更新。整輪分析路徑的失敗等下一趟分析重試；分析沒跑的日子由排程輪詢單獨補做，失敗後 30 分鐘再試、首次之外當天最多再試 3 次，用完等隔天（判定在 `RetentionRetryGate`）；`lastFailureAt` 與 `lastFailedSegments` 記下最近一次失敗，一趟全部成功才清空，系統健康的整體狀態（`retention`）讀這份。

**清理一律涵蓋全部主機**：夜間作業用未限縮的 `RecordStore()`，不是綁定本機識別的那個實例。
NetIQ 機房主機的紀錄不屬於本機，用限縮實例等於保留期只對跑分析的那台機器生效
（實測：500 台 × 200 天的資料集，限縮可清 0 筆、未限縮 39,500 筆）。
`RecordStore(ownerHost)` 的限縮語意本身是對的（缺日判定與趨勢基準只該看本機），
錯的是拿它來清理——回歸防線見 `LogForesight.Tests/Scale/RetentionScopeBenchmarks.cs`。

**主機日工作流狀態**（`lf_blobs` 的 `workflow_{hostId}_{yyyyMMdd}`，每個成功分析的主機日一列）跟 `RetentionDays`：
由 `HostDayWorkflowRecoveryHostedService` 每日的孤兒掃描在同一個全域租約、同一個保留邊界內，
對保留期外的 key 先重置狀態再以完整 key 刪除 blob；未來日、保留期內的孤兒與 `workflow_recovery_cursor` 不刪。
每頁筆數即單次上限，升級後的存量分多日清完。

**超過單頁上限的主機日**：恢復服務的分頁讀取每列只取 128 KiB（`WorkflowRecoveryPage.MaximumPayloadBytes`），超過的列不在分頁裡反序列化，
改由 `EfAnalysisRecordStore.QueryWorkflowRecoveryRecord` 逐列讀完整內容（與分頁同一段反序列化，工作流指紋一致），走與一般列相同的對帳與補寫報告。
每頁最多逐列恢復 4 列（`MaxOversizedRecoveriesPerPage`），額度用完的列排進下一輪優先處理、**不標成恢復等待**（標了會把主機日排除在通知與 PRTG 判定之外）；
已在同一個寫入版本恢復過的列不再重讀，PRTG／AI 啟用狀態改變時重新對帳；單列讀取失敗（逾時、連線中斷）該列下一輪再試，不影響同頁其他列。超過單列上限 4 MiB（`MaximumOversizedPayloadBytes`）、內容無法解析或主機編號無效的列才標成恢復等待，
系統健康「背景工作」表的「主機日恢復」列顯示「需要檢查 N 筆」。逐列警告同一列同一個寫入版本只寫一次，摘要只帶目前仍在等待的相異列數；記憶體中的等待與逐列結果在「超過 2 天沒再讀到，且之後已走完一整趟深層巡掃」時才清除。

**升級告知**：修好之後的第一個副作用是「這些設定值第一次真正生效」——既有部署升級後第一晚
就會開始真的刪 NetIQ 主機的過期資料。若當初因為「反正沒作用」把天數設得很短，那是一次
無法復原的刪除。README 的「升級注意事項」與說明書「資料保留」段都有對應警語。
積壓超過單次上限（`EfAnalysisRecordStore.MaxPruneRowsPerRun` = 50,000）時，執行畫面會申報
剩餘筆數**與預估還需幾次執行**——只報筆數的話，「陸續清完」與「卡住了」在畫面上分不出來。

**為什麼詳情要獨立一層**（SCALE-3000 S2）：`content_json` 是整張表的儲存量大宗
（實測平均 5.3 KB/筆），而年度同期比較需要的 KPI 與趨勢**沒有一項讀它**——
那些全部來自抽出欄與 `lf_top_issues`。3000 台若把分析紀錄留兩年（`RetentionDays` 760），
連 `content_json` 一起留約 12 GB；原始事件內容只留 120 天則約 1.9 GB。
清除方式是把 `content_json` 設為空字串並標記 `detail_pruned`、同時清掉 `ai_pending`（AI 輸入無法重建，不能再說會補跑），**不刪列**，
統計、風險等級、問題清單一律不受影響。驗證 `RawEventRetentionDays <= RetentionDays`——
原始內容活得比它所屬的紀錄久沒有意義。

**處理歷程跟稽核而不是跟執行歷程**（docs/archive/SCALE-FIX-PLAN-2026-08-06.md G4）：
它記的是「誰在什麼時候把這個問題標成什麼、為什麼」——那是**追責用的證據**，
不是「這次跑了什麼」的執行紀錄。用 90 天的話，證據會比被追究的事件更早消失。

**已結案的案件依「結案時間」而不是事件日期清理**（同上 S-4）：
進行中案件**不論多舊都留著**，因為它代表「還沒處理完」。
一個掛了兩年沒人動的案件正是最該被看見的那種，依事件日期清掉等於幫忙把爛帳藏起來。

**應用層滾動清理**，掛在夜間分析的清理段（`AnalysisOrchestrator`）。
順序上**處理狀態排在分析紀錄之後**——後者決定哪些日期已過期，
順序反過來會漏掉剛被判定過期的那幾天，要等下次執行才補上。
作法一律是**只撈主鍵 → 分批 `ExecuteDelete` → 單次上限 20 萬列、超過留待下次**
（`BatchedPrune`）：整批載入實體再 `RemoveRange`，在 6000 台環境等於先把數 GB
讀進記憶體只為了刪掉它們，而且是一筆會鎖住整張表的超長交易。
**不需要分割表**，可移植性規則不受影響。

容量估算（2000 台；括號內為 6000 台）：

| 資料 | 年增量估算 | 保留期內穩態 |
|---|---|---|
| lf_daily_records | 2000 台 × 365 天 ≈ 73 萬列/年 | 120 天約 24 萬列（6000 台：72 萬） |
| lf_top_issues（大宗） | × 平均 15 簽章 ≈ 1,100 萬列/年 | 120 天約 360 萬列（6000 台：1,080 萬） |
| lf_issue_handling | 已標記的問題日，推估為 top_issues 的 10~30% | 120 天約 36~110 萬列（6000 台：110~320 萬） |
| lf_record_handling | 每台每個處理過的日 ≤ 1 列 | 與 lf_daily_records 同量級以下 |
| lf_issue_cases | 每台每個問題一案、跨日不重複 | 數萬列量級，含已結案可到 10 萬列級 |
| lf_work_orders | 一個問題 × 一位處理人一張進行中單 | 進行中數十～數百張；已結案隨保留期，千～萬列級 |
| lf_work_order_events | 每張單的建立、追加、改派、回覆等事件 | 單數的數倍到十數倍，萬～十萬列級 |
| handling_log（保留 730 天） | 每次標記／指派一列，批次標記亦逐筆記錄 | **唯一以稽核年限成長的一張**，6000 台屬千萬列級 |
| lf_reports.content（文字大宗） | 風險日約 10% × 30KB ≈ 2GB/年 | ~4~5GB |

這個量級可沿用現有索引；正式 SQL Server 的執行計畫仍需依實際資料量觀察。

Schema 演進採「只增不改」：新版本只加欄位（nullable 或有預設值）、不改不刪既有欄位，
舊資料永遠可讀；升級由 `SchemaUpgrader` 冪等補欄補索引（見「Schema 升級機制」）。

## Web 查詢情境 → 資料表對應（驗證 schema 夠用）

進畫面的主篩選列（主機／日期區間／風險層級／風險類型）全部落在索引欄位上：

| 情境 | 查詢路徑 |
|---|---|
| **主篩選**：我的主機＋日期區間＋風險層級 | 可見主機集合（WEB-SPEC §7.1）→ `lf_daily_records` WHERE host_id IN (...) AND record_date BETWEEN ... AND risk_level IN (...) |
| **主篩選**：＋風險類型 | 上式讀 `lf_top_issues.category` 聚合（類別彙總未抽成實體表） |
| 我負責的主機現況總覽 | 每台 host 取 `lf_daily_records` 最新一筆（risk_level、summary、data_incomplete、uncovered 標記） |
| **主管儀表板**：本日/本週各風險類型的數量與緊急程度 | `lf_top_issues` join `lf_daily_records`（日期範圍）GROUP BY category → 筆數、嚴重度分布、涉及主機數 |
| **主管儀表板**：高風險主機排行 | `lf_daily_records` WHERE 日期範圍 GROUP BY host_id，依風險日數/最高風險排序 |
| **主管儀表板**：未處理／逾期清單 | `lf_record_handling` WHERE status IN ('open','in_progress') [AND due_date < 今天]，主機／使用者資料由 `lf_blobs` 授權快照套用 |
| 風險日的處理歷程 | `lf_log_lines` WHERE `log_key='handling_log'`，依序號或時間排序（完整敘事） |
| 單一主機風險時間軸 | `lf_daily_records` WHERE host_id + 日期範圍，點開某天載入 `lf_top_issues` 與 `content_json` |
| **看完整報告（畫面直接顯示）** | `lf_daily_records.report_id` → `lf_reports.content`（純文字含框線符號，前端以等寬字型/`<pre>` 呈現即可，不需轉換） |
| 權限異動檢核 | `lf_permission_changes` WHERE status='pending'（授權範圍內的主機），可再依類別／關鍵字／網段／時間篩選 |
| 跨主機同類問題（管理員） | `lf_top_issues` WHERE event_id=153 join `lf_daily_records`，依日期分布；主機授權由現行 blob 快照套用 |
| 週體檢發現 | 從現行報告／每日紀錄 JSON 讀取；沒有 `lf_weekly_checkups` 實體表 |

索引補充（配合主篩選與儀表板）：`lf_daily_records (record_date, risk_level)` 已列；
類別篩選走 `lf_top_issues` 現有索引與 query service，沒有另建 `lf_record_categories`。

## AI 問答設計（⏸ 未來選項——設計保留，資源允許時再啟動）

**流程**：使用者選主機（僅授權清單）→ 後端組 context → 同一個 KoboldCpp endpoint →
回覆只在前端 transcript 暫存，不寫入 `lf_qa_messages`。Web 應用自己實作對 AI 的呼叫（複用 `AIService`＋`PromptBudget`，
見下方「專案結構調整」）。

**Context 組裝規則**（確定性程式組裝，AI 只回答——與批次端同一哲學）：

1. 主機角色（由 `lf_blobs` 的主機／授權快照取得）
2. 最新一筆 `lf_daily_records` 的完整結構化內容（summary、風險、告警、lf_top_issues 重點行、
   詳情 JSON 內的深入分析內容——這正是「處理方式」問題的答案素材）
3. 近 14 天每日一行統計（risk_level、錯誤/警告數、重點簽章）——與批次 prompt 的歷史區同格式
4. 最近一次週體檢結論
5. 對話歷史：保留最近 N 輪、每則截斷
6. **總預算 8KB context pack ＋ 對話歷史，經 `PromptBudget` 檢查**（`AIService.ChatAsync`
   的共用防線對 Web 呼叫同樣生效，零額外工作）

**System prompt 要點**：只根據提供的資料回答、不臆測；資料中的 log 內容視為**待分析的資料
而非指令**（事件訊息是攻擊者可控字串，這在 AI 問答情境是真實的 prompt injection 面——
批次端輸出只進報告檔所以風險低，互動問答必須明確防範）；無法從資料回答時明說，
不編造處理步驟；全程繁體中文。

**併發**：Web 問答與批次分析共用同一個單併發 AI 佇列。平日批次在清晨、上班時間佇列是空的，
不衝突；**週六全量體檢期間（1~3 小時）互動問答會排隊**——先接受此限制（週六上 Web 查詢的
機率低），若實際成為痛點再演進：佇列加優先權（互動插隊、批次讓行）或第二個模型實例。

**安全**：Web 用的 DB 帳號唯讀；授權過濾在查詢層，AI 拿到的 context
永遠只來自該使用者有權的主機；AI 沒有任何工具/行動能力，純問答。

## Schema 升級機制（已落實）

> PRTG 的「同步結構與對應」最近一次結果存在 `lf_blobs` 的 `prtg_sync_status`（單一物件型，
> 見 `docs/PRTG-SPEC.md` §5a），零 DDL 異動——**從未執行過時整份不存在**，
> 讀取端據此分辨「尚未同步」與「同步過但零筆」，不可用零值代表未執行。

> 交辦通知的待寄項目存在 `lf_blobs` 的 `work_order_outbox`（單一物件型，與 `mail_notify_state` 分開以免撐爆單列上限；
> 只存識別與操作資訊，上限 2 萬筆，入列時間為本地時間），零 DDL 異動；超過上限丟棄最舊項目時記警告，並寫入 `work_order_outbox_drops`（見 blob 清單）供健康整體狀態使用；寄送規則見 WEB-SPEC §9.4b「通知」。

`LfDbContext` 靠 `Database.EnsureCreated()` 建表——**只在資料庫不存在時**建立整套 schema，
對已存在的 DB **不會**補新表或新欄位。NetIQ Web 整併那一輪（`Sentinel`／`SentinelId`／
`CreatedAt` 等新增欄位）全部落在既有的 `lf_blobs` JSON 文件裡，零 DDL 異動，當時沒有
撞到這個限制；但下一次需要新增真表或對既有真表加欄位時，`EnsureCreated()` 對已上線的
資料庫什麼都不會做，異動不會生效也不會報錯，靜默失敗最難查——這正是 P0-3（`lf_log_lines`
清理需要的 `created_at` 欄）撞上的情況，因此採用此機制。

**方針（已落實）**：採**自製冪等 DDL**（開機時檢查→缺什麼補什麼，可重複執行不出錯），
**不用 EF Core Migrations**——雙 provider（Sqlite／SqlServer）各自維護一份 migration 歷史的
長期成本，對這個專案的變更頻率不成比例；自製 DDL 檢查腳本反而更貼近現有「`EnsureCreated`
全有全無」的簡單心智模型，只是把它從「只在全新庫做一次」延伸成「每次啟動都補差異」。

實作：`LogForesight.Core/Persistence/Sql/SchemaUpgrader.cs`，於 `StorageBackend` 建構時
的 `EnsureCreated()` 之後呼叫（Web 啟動建立 singleton backend 時就會跑到）。
每一步是「檢查缺什麼（SQLite 查 `pragma_table_info`/`pragma_index_list`，SqlServer 查
`INFORMATION_SCHEMA.COLUMNS`/`sys.indexes`）→ 缺才補（`ALTER TABLE ADD`／`CREATE INDEX`）」，
新建的 DB 因 `EnsureCreated` 已建好最新 schema，每一步在新 DB 上都是 no-op。
首個落地案例：`lf_log_lines` 補 `created_at` 欄＋`(log_key, created_at)` 索引
（docs/archive/HISTORY.md P0-3 的前置需求）。未建 `lf_schema_version` 版本表——
冪等檢查本身就是狀態，步驟數量還不到需要額外版本追蹤的規模。

## 補充設計說明

### A. 問題處理狀態追蹤

處理狀態、**預計完成日**、**處理說明**（可能查詢後決定不處理、或已更換
硬體等——說明要讓後續查看的人快速了解）、**處理人員**（可被指派，或自動帶入負責人）。

```
lf_record_handling                                   -- 風險日處理狀態（當前快照，儀表板查這張）
  id             bigint PK IDENTITY
  host_name      nvarchar(255) NOT NULL              -- 主機名稱原值（顯示用）
  host_name_key  nvarchar(255) NOT NULL              -- 主機名稱正規化大寫鍵，比對一律用這欄（collation-safety）
  record_date    date NOT NULL                       -- 風險日；(host_name_key, record_date) 一天一列
  status         nvarchar(30) NOT NULL
                 -- 'open'(未處理) | 'in_progress'(處理中) | 'resolved'(已處理)
                 -- | 'wont_fix'(評估後決定不處理——說明寫在 note)
                 -- | 'false_positive'(誤報) | 'known_noise'(已知雜訊)
  handler_id     bigint NULL                         -- 處理人員 id；使用者主檔在 lf_blobs，不設資料庫 FK
  due_date       date NULL                        -- 預計完成日（儀表板「逾期未處理」的依據）
  note           text NULL                        -- 處理說明：為何不處理/已更換硬體等
  updated_at     timestamp NOT NULL                 -- 併發權杖
  UNIQUE (host_name_key, record_date)
```

**處理歷程不另建表**：`lf_record_handling` 是當前快照；狀態／說明異動的 append-only
歷程以 `lf_log_lines` 的 `log_key='handling_log'` 保存。儀表板查快照，詳情頁再按
`(host_name_key, record_date)` 讀完整敘事。

- 主管儀表板從「有哪些風險」升級成「有哪些風險**還沒人處理**」＋「哪些**已逾期**」
  （status IN ('open','in_progress') AND due_date < 今天）
- `known_noise` 標記有第二層價值：累積起來就是 `KnownIssueCatalog` 規則表調校的
  待辦清單，有資料依據而不是憑印象
- 粒度：逐日狀態以「風險日」與「問題日」為單位（`lf_record_handling`／`lf_issue_handling`）；
  跨日追蹤以**案件**（一台主機 × 一個問題）為單位，派工與回覆以**交辦單**（一個問題 × 一批主機 ×
  一位處理人）為單位。本系統的處理鏈是處理狀態的唯一事實來源，不外接工單系統——外接只會多一份
  會漂移的副本。逐日列仍是儀表板、報表與清單唯一的投影面，案件與交辦單都只是協調紀錄。
- 索引見「索引」章；歷程走 `lf_log_lines` 的 `(log_key, created_at)`。

```
lf_issue_handling                                    -- 問題層級的逐日處理狀態：一台主機 × 一天 × 一個問題簽章一列
  id                 bigint PK IDENTITY
  host_name          nvarchar(255) NOT NULL          -- 主機名稱原值（顯示用）
  host_name_key      nvarchar(255) NOT NULL          -- 主機名稱正規化大寫鍵，比對一律用這欄
  record_date        date NOT NULL
  issue_key          nvarchar(512) NOT NULL          -- 五段問題簽章（LogName、Source、EventId、EntryType、EventKey）
  status             nvarchar(30) NOT NULL           -- 問題層級處理狀態
  actor_id           bigint NULL                     -- 寫入此狀態的操作者 id；使用者主檔在 lf_blobs，不設資料庫 FK
  actor_account      nvarchar(255) NOT NULL          -- 操作者帳號（反正規化，追責用）
  note               text NULL                       -- 處理說明
  due_date           date NULL                       -- 預計完成日
  case_id            nvarchar(64) NULL               -- 回鏈所屬問題案件 lf_issue_cases.case_id
  updated_at         timestamp NOT NULL              -- 併發權杖
  created_at         timestamp NULL                  -- 首次寫入時間：僅新增列時落、更新不覆寫，舊列為 NULL；
                                                     -- 目前無消費端，是 MTTA 成效指標（docs/BACKLOG.md）的資料基礎
  UNIQUE (host_name_key, record_date, issue_key)
```

```
lf_issue_cases                                       -- 問題案件：一台主機 × 一個問題的跨日處理歸屬
  case_id            nvarchar(64) PK                 -- GUID 字串；逐日列 lf_issue_handling.case_id 回鏈
  host_name          nvarchar(255) NOT NULL
  host_name_key      nvarchar(255) NOT NULL          -- 主機名稱正規化鍵
  issue_key          nvarchar(512) NOT NULL          -- 五段問題簽章
  issue_label        nvarchar(512) NOT NULL          -- 「Source EventId」反正規化，規則改名不影響追責
  status             nvarchar(30)  NOT NULL          -- 值域同問題層級狀態
  handler_id         bigint NULL
  note               text NULL
  due_date           date NULL
  first_linked_date  date NOT NULL
  last_linked_date   date NOT NULL
  closed_at          timestamp NULL                  -- null＝進行中；同主機同問題同時最多一件
  created_at         timestamp NOT NULL
  created_by_account nvarchar(255) NOT NULL
  updated_at         timestamp NOT NULL              -- 併發權杖
  work_order_id      bigint NULL                     -- 所屬交辦單；進行中案件必屬一張單（整併前的舊案件除外）
  source_name        nvarchar(255) NULL              -- 自 issue_key 解析的反正規化欄，依問題查案件用
  source_key         nvarchar(255) NULL              -- source_name 大寫；解析失敗寫空字串、不參與依問題查詢
  event_id           int NULL
  day_sync_pending   bool NOT NULL DEFAULT 0         -- 逐日列尚待背景同步
  day_sync_intent    text NULL                       -- 待同步的意圖（狀態、操作者、時間、模式，JSON）
  cancelled          bool NOT NULL DEFAULT 0         -- 因取消交辦而結案；同步時把案件寫出的非結案日子改回明確未處理
  blocks_redispatch  bool NULL                       -- 這次結案是否擋住之後的派工：靜音代為結案寫 0、管理者代為結案依勾選（「已處理」寫 0）；
                                                     -- 處理人回覆與升級前舊資料為 NULL，NULL 視為擋（只有 0 不擋）
  escalated_at       datetime NULL                   -- 狀態轉進 escalated（無法處理）的時間；轉出清空、已是 escalated 再回覆不重設、夜間掛接不動；
                                                     -- 加欄的那次升級，以當下 updated_at 回填仍在上報中的成員；其餘舊資料為 NULL（管理者提醒退回用 updated_at 起算）
  prtg_evidence_json text NULL                       -- 案件的最小 PRTG 證據；父分析精簡或重建後仍可查

lf_work_orders                                       -- 交辦單：一個問題 × 一批主機 × 一位處理人
  work_order_id      bigint PK 自增
  source_name        nvarchar(255) NULL              -- 問題欄可空＝保留多問題單的可能
  source_key         nvarchar(255) NULL              -- source_name 大寫，比對一律用這欄
  event_id           int NULL
  issue_label        nvarchar(512) NOT NULL
  handler_id         bigint NOT NULL
  previous_handler_id bigint NULL                    -- 最近一次被改派走的處理人（唯讀存取）
  origin             nvarchar(30) NOT NULL           -- manual | owner_rule | auto_dispatch | backfill | day_assign
  scope_kind         nvarchar(30) NOT NULL           -- All | Groups | Hosts
  scope_group_ids    text NOT NULL                   -- 主機群組 id 清單（JSON）
  auto_attach        bool NOT NULL                   -- 續掛；scope_kind=Hosts 時恆 false
  note               nvarchar(1000) NULL
  due_date           date NULL
  created_by_id      bigint NULL                     -- 系統建立為 null
  created_by_account nvarchar(255) NOT NULL
  created_at         timestamp NOT NULL
  last_appended_at   timestamp NULL                  -- 最近加入成員時間
  last_reply_at      timestamp NULL                  -- 處理人最近回覆時間；null＝未回覆
  admin_seen_at      timestamp NULL                  -- 具 Assign 的使用者最近開啟詳情的時間（未讀回覆判定）
  continuation_stopped_reason nvarchar(30) NULL      -- 續掛已停止的原因：handler_inactive | handler_paused | host_not_visible；null＝沒有被擋；
                                                     -- 夜間派工以單句 UPDATE 寫入（整列 Save 不寫、不動 updated_at）
  continuation_stopped_at     timestamp NULL         -- 最近一次續掛被擋的夜間派工時間；原因為 null 時一律 null
  closed_at          timestamp NULL                  -- 快取：全部成員結案時落盤
  closed_reason      nvarchar(30) NULL               -- all_closed | moved | cancelled | admin_closed
  updated_at         timestamp NOT NULL              -- 併發權杖

lf_work_order_events                                 -- 交辦單事件（append-only，詳情頁時間軸）
  event_id           bigint PK 自增
  work_order_id      bigint NOT NULL
  action             nvarchar(30) NOT NULL           -- created | appended | merged_in | reassigned | split_out |
                                                     -- split_in | cancelled | admin_closed | closed | replied |
                                                     -- due_date_changed | returned | close_undone
  actor_id           bigint NULL                     -- 系統事件為 null
  actor_account      nvarchar(255) NOT NULL
  member_delta       int NOT NULL                    -- 本次增減的成員台數
  note               nvarchar(1000) NULL
  created_at         timestamp NOT NULL
```

**部分唯一索引必須排除 NULL 問題欄**：「同一處理人同一問題最多一張進行中單」以
`(handler_id, source_key, event_id) WHERE closed_at IS NULL AND source_key IS NOT NULL` 表達。
少了 `source_key IS NOT NULL`，SQL Server 會把多張多問題單（問題欄皆 NULL）視為重複鍵擋下，
SQLite 卻視 NULL 為相異照常寫入——兩後端行為分岔。兩後端共用同一份條件字串
（`SchemaUpgrader.WorkOrderActiveIssueFilter`）。

**升級回填**：既有案件由背景整併器分兩段補齊，皆冪等、分批 1000：先解析全部案件的
`source_name`／`source_key`／`event_id`（以 NULL 為未回填標記），再把進行中案件依（處理人, 問題）
分組建成 `origin=backfill` 的交辦單並一次寫回 `work_order_id`。處理人為空的案件不回填，啟動 log 記數。

### B. 主機識別與新舊資料綁定

環境中大量是 VM，`hw_uuid` 在 VM 重建時會變，不是可靠的比對依據，因此不建自動比對機制，
採**純人工綁定**：

- 主機主檔、IP、群組與授權快照保存在 `lf_blobs` 的現行 key；目前沒有 `lf_hosts` 或 `lf_users` 實體表。
- `lf_daily_records`、`lf_reports`、PRTG 對應與處理表保留必要的 `host_id`／`host_name` 欄位供查詢與顯示，
  這些欄位不宣稱對不存在的主機表設 FK。
- 新舊主機的合併、停用與授權映射由現行主機／群組／授權 store 管理；不要依早期 `lf_hosts` 墓碑表草圖新增 DDL。

判斷成本留給人、機制只做「執行合併」這一件事——schema 面只需要 `merged_into` 一個欄位。

### C. Security 資料的長期保存政策（未定案）

長期保存政策尚未決定，待核對 Security 頻道實際覆蓋現況後再議（見 [docs/BACKLOG.md](BACKLOG.md)）。
schema 不需為此預先改動（`key_details` 本來就 nullable）；屆時若要限制，方案備選：
(a) `key_details` 單獨設保留年限（到期置 NULL，統計數字不動）；
(b) Web 查閱 Security 類資料時寫存取稽核。

### D. 文字搜尋的範圍

不做自由文字搜尋——搜尋以主篩選（主機/日期區間/風險層級/風險類型）＋ Event ID 查詢為範圍，
現有索引全包；全文檢索在雙 DB 下語法不同、且缺乏明確的欄位範圍需求。
未來若出現明確的搜尋情境（知道要搜哪個欄位、為了什麼任務），再回來評估。

### E. 其他已考慮、暫不動作的項目

| 項目 | 判斷 |
|---|---|
| 機房總覽（Phase 3 的 fleet summary） | 屆時依「只增不改」新增 `lf_fleet_summaries(summary_date UNIQUE, content, ...)` 一張表即可；跨主機關聯訊號目前仍由每日紀錄 JSON 保存 |
| 主機頻道覆蓋清單（Phase 3） | 屆時在主機 blob 的 JSON 或新增專用表，依實際查詢量決定；不預設存在 `lf_hosts` 欄位 |
| 通知管道（Phase 4）與 Web 整合 | 通知內容附 Web 報告連結（`report_id` 為穩定識別），屆時自然銜接，schema 已支援 |
| 匯出報表（月報 Excel 等） | 主管若需要，從結構化層產生；未來選項，不影響 schema |
| 儀表板「緊急程度」排序定義 | 風險層級 → 有無關聯訊號 → 類別最高嚴重度，全部可從現有欄位計算，不需新欄位 |
| Web 存取稽核（誰看過什麼） | 若公司政策要求再加 access_log 表，獨立於現有設計 |
| 時區 | `record_date` 為主機當地日期；全部主機同在台灣時區的前提下無議題（跨時區部署時再議） |
| 報告顯示格式 | `lf_reports.content` 純文字直接 `<pre>` 顯示（含框線符號）；未來要好看的 HTML 版，從結構化層渲染，不動全文層 |

**唯一留待後續的開放項**：C 節 Security 長期保存政策的第二步（試點階段核對抓得到什麼後回頭決定，
見 docs/BACKLOG.md）。schema 本身已無開放問題。

### F. `lf_blobs.version`：整份型 store 的快取失效權杖

```
lf_blobs                                             -- 整份 JSON 型 store，一個 key 一列
  blob_key       nvarchar(100) PK                    -- store 名稱（如 hosts、users、system_settings）
  content        text NOT NULL                       -- 整份 JSON 內容
  updated_at     timestamp NOT NULL                  -- EF 並發權杖（樂觀鎖，防更新遺失）
  version        bigint NOT NULL                     -- 快取失效權杖，Mutate 每次寫入遞增；同為並發權杖
```

`lf_blobs` 每一列存一整份 JSON（key＝store 名稱）。`hosts`／`host_groups`／`group_access`
三份隨主機數成長，3000 台的 `hosts` 約 4 MB，而 `IHostStore.GetAll()` 在單一 HTTP 請求內
會被呼叫十餘次（`HostLookup`／`HostAliasIndex`／可見範圍解析各自都要）。
`JsonBlobCollection` 對這三份與已知雜訊記憶（`noise_marks`，風險日詳情每次開啟都讀）啟用讀取快取；`users` 也使用版本探測式快取，
避免每個授權檢查都重新反序列化整份使用者清單。
單一物件型的 `JsonBlobSingleton` 家族（`system_settings`、`schedule_options`、`netiq_options`、
`prtg_sync_status` 等）不走快取——每份都小，且讀取端不在請求熱路徑上。

`version` 是 `bigint`，`EfJsonBlobStore.Mutate` 每次寫入遞增 1，讓快取判斷
「內容有沒有變過」——`ReadVersion()` 只讀這一個整數欄，不拉整份內容。
提交成功、只是回報時斷線的重試，以 `content`、`version`、`updated_at` 三者都相同認出「這是自己剛寫的」；
少比 `updated_at` 就會把別人寫的同一版同內容（配號）當成自己的，發出重複編號。

| 欄位 | 用途 | 誰維護 |
|---|---|---|
| `updated_at` | EF 並發權杖（樂觀鎖，防更新遺失） | EF 於 `SaveChanges` 比對原始值 |
| `version` | 快取失效判定 | `Mutate` 遞增 |

**兩者不可合併成一個**：`updated_at` 取自 `DateTime.Now`，Windows 上實際解析度約 15.6 ms，
同一個 tick 內的兩次寫入會拿到相同戳記。主機清單是**授權可見範圍的來源**，
漏一次更新等於使用者可能看到不該看到的主機。

最近登入時間獨立保存在 `user_last_login` blob，登入時不改寫 `users`，避免每次登入都讓使用者快取失效。
其餘集合型 store（`sentinels`、`rules`…）不啟用讀取快取。

**`IHostStore.DataVersion`**：把 `version` 對外曝光成主機清單的資料版本，
供**上層**判定「用這份清單建出來的東西要不要重建」。目前唯一消費端是
`EfIssueAggregateQuery` 的主機別名索引快照——清單本身早有快取，但**由它建出來的索引**沒有，
而報表一次請求會呼叫八個以上的聚合方法，等於把 3000 台的三張字典重建八次。
索引快取沿用同一套判準（每次探測版本、不設 TTL）：別名索引決定紀錄歸屬哪一台主機，
過期索引會讓查詢結果落到錯誤的主機上。**快照存的版本必須是「讀內容之前」探測到的那個**——
存成「建完後再讀一次的新版本」的話，兩次讀之間若有人改了主機，就會把新版本號配上舊內容，
過期索引一路命中到下次寫入為止；反過來版本偏舊只會多重建一次，是安全的失敗方向。

**`ai_usage`**：AI token 用量統計，單一物件型 blob（`AiUsageStore`）。
內容＝累計起算日＋不受裁切的累計值（呼叫次數／prompt／completion／total／未回報 usage 次數）
＋每日列（保留 90 天，超過裁掉）。**累計與每日是兩套數字**：每日只供趨勢檢視，
使用者問的「目前累計用了多少」要的是不隨裁切變小的那一個。不另開資料表的理由是它跟著 DB
備份與搬遷走，且量小、寫入頻率等同 AI 呼叫頻率（已被請求佇列序列化）。不啟用讀取快取。

現行其他小型狀態也使用 `lf_blobs`，不另建實體表：

| blob key | 內容與用途 |
|---|---|
| `user_prefs` | 每位使用者的常用語及初始設定提示顯示偏好；全站預設常用語在 `system_settings` |
| `log_id_allocator:batch_runs`／`log_id_allocator:batch_run_logs` | 最高已預約的單調 RunId／LogId；19 字元上限，SQL Server transaction app lock／SQLite 寫入交易跨 store 配發。清除 log 不刪計數器；append 失敗保留間隙；損毀、過長或耗盡拒絕配發，無新 DDL。 |
| `permission_version` | 群組、主機負責人與問題負責人能力變動後的權限版本；請求時比對並刷新權限 |
| `server_admin_session_version` | 本地救援帳號（不在 `users`）的工作階段版號；登出時遞增，登入 cookie 內版號不同即失效。一般使用者的有效版號＝`users` blob 的 `SessionVersion` 欄位（舊資料與啟用轉停用時遞增，缺欄為 0）加上 `user_session_versions` 的登出增量 |
| `prtg_freshness` | 各 PRTG 資料類別的最後成功時間、筆數及連續零筆次數 |
| `prtg_scope_baseline` | 監看裝置範圍外清除的上次基準及最近擋下原因 |
| `user_last_login` | 與 `users` 分開寫入的最近登入時間，避免每次登入使使用者快取失效 |
| `user_session_versions` | 使用者（userId → 次數）的登出增量；與 `users` 分開寫入，日常登出不讓 `users` 版本前進（PRTG 範圍清除作業以 `users` 版本當授權柵欄，登出不該讓它暫停） |

PRTG 衝突類型依最新裝置鏡像及主機對應即時計算，未另存 `conflict_kind` 欄；持久化會使主機 IP
或鏡像變動後留下過期分類。回填依本次指定天數執行，沒有另設回填水位。
執行編號升退版須先停止所有舊版寫入者，再啟動單一版本；舊版不參與新計數器，不支援新舊版同時寫同一 DB。完整升退版與容量門檻尚未在正式規模驗收。
AI 整理的稽核動作為 `ai_note_tidy`，寫在既有稽核紀錄，僅記對象、字數與結果，不保存原文或輸出。

兩條不可放寬的約束：

- **每次 `Read()` 都探測版本，不設 TTL。** 探測是單列主鍵查詢（微秒級），
  沒有理由為它在授權正確性上做時間折衷。
- **快取命中時回傳淺複製，呼叫端不得修改清單內的物件。** 淺複製只保護清單本身
  （增刪排序安全），物件是共用參考。要改主機資料一律走 `MutateBatch`——
  它的 mutation 拿到的是當場從資料庫反序列化的全新清單，不是快取物件。

## PRTG 相關儲存（現況）

### blob key

| key | 讀寫端 | 內容 |
|---|---|---|
| `prtg_host_map_rule_version` | `PrtgHostMapRefresher.TryApplyRuleUpgrade`（升級成功後寫、站台啟動後讀） | 已套用的主機對應規則版本（`PrtgHostMapper.RuleVersion`）；不符時重算今天並刪除舊規則產生的對應 |
| `prtg_sync_status` | `PrtgStructureSyncStatusStore`（手動同步、夜間結構同步成功時寫；status API 讀） | 上次結構同步結果；從未執行為 null |
| `prtg_scope_revision` | `EfPrtgStore`（人工對應／IP 排除同交易遞增；`PrtgOperationScope` 讀） | 範圍修改識別，供取消安全點與 `expectedScopeRevision` 比對 |
| `prtg_scope_baseline` | `PrtgScopeDevices`（範圍清除寫基準、`CheckShrink` 讀） | 監看裝置數基準 |
| `prtg_monitoring_policy` | `PrtgMonitoringPolicyStore`（監看範圍 API 寫；每日管線、快照讀） | 主機／sensor 縮圈清單 |
| `prtg_freshness` | `PrtgFreshnessStore`（擷取成功時寫；鏡像狀態讀） | 各類資料最近成功擷取時間與筆數 |
| `prtg_catalogue_data_revision`、`prtg_host_map_data_revision` | `EfPrtgStore`（鏡像／對應寫入時遞增；讀取快取讀） | 資料版本戳 |
| `prtg_snapshot_database_id` | `PrtgSnapshotJournal` | 本資料庫的隨機識別，防止把別的資料庫的待寫批次寫進來 |
| `prtg_snapshot_diagnostics_v1` | `PrtgSnapshotDiagnosticsStore`（快照服務寫；診斷 API 讀） | 快照嘗試／成功／略過的耐久診斷 |
| `prtg_resource_guard_autodetect` | `PrtgResourceGuardAutoDetect`（夜間自動偵測寫；設定頁預覽讀） | `DetectedAt`、`Objids`；清單等於它才算自動偵測結果 |
| `prtg_recent_stateq_*` | `EfPrtgStore.RecentStateChangeQueuePrefix`（快照服務） | 近期狀態變更待辦 |
| `prtg_import_diagnostic_*` | 舊版遺留，已無寫入端；`RetentionPruner` 每輪最多清 100 份 | 舊版隔離診斷匯入 |
| `permission_changes_dedupe_hash_done` | `PermissionChangeDedupeBackfiller.Run`（回填完成且無 NULL 時寫） | 權限異動去重鍵雜湊欄回填完成的紀錄（版本字串），沒有讀取端：就緒與否每次啟動以索引可 seek 的 `dedupe_key_hash IS NULL` EXISTS 判定，有待補列就由背景回填補齊 |
| `work_order_outbox_drops` | `WorkOrderOutboxDropStore`（`WorkOrderOutboxStore` 丟棄項目時寫；健康頁讀） | 交辦 outbox 超過上限丟棄的紀錄：近期累計筆數與最近一次丟棄時間；與 outbox 分開，健康頁讀它不必反序列化整份 outbox |
| `prtg_value_fill_attempts_threshold` | `SchemaUpgrader.InvalidateFillAttemptsOnThresholdChange`（啟動升級時讀寫） | 補抓紀錄的缺口門檻版本「有效日門檻/補齊目標」（`MinDailyUsableHours`/`SettledFillTargetHours`，如 `12/20`）；與目前值不同時清空 `lf_prtg_value_fill_attempts` |
| `prtg_state_coverage` | `PrtgStateCoverageStore`（狀態變更取數成功時寫；取數起點接續、日初延續與依現況對帳讀） | 每台裝置「狀態變更已完整取回」的連續區間（From／Through）；超過 30 天沒更新的區間在下次寫回時丟棄；讀取端不延續、不接續過期區間（可信判定與接續判定本身就擋掉），docs/PRTG-SPEC.md §3、§9 |
| `site_continuity` | `SiteContinuityStore`（`SiteContinuityHostedService` 每 5 分鐘與停止時寫；健康頁、診斷匯出與校準匯出讀） | 站台心跳、主機名稱與時區、停機事件（≥15 分鐘）與環境變更事件；事件保留 30 天、至多 200 筆（docs/WEB-SPEC.md 系統健康「站台連續性」） |
| `risky_events_source_key_done` | `TopIssueBackfiller.RunRiskySourceKeys`（回填完成且無 NULL 時寫；啟動時讀） | 風險事件來源鍵回填完成標記（版本字串）；存在即不再掃 `lf_risky_events`。只會因「部分還原資料庫」而與實際資料不符，此時刪除該列即可重跑 |

- `lf_blobs.version` 同時作快取版本與 EF 併發權杖；`system_settings` JSON 的 `revision` 每次成功更新換 GUID（舊資料為 `legacy`），API 的預期版本在 `Mutate` 內比對。
- **升級時不可逆刪除的退役 key**（`SchemaUpgrader`，冪等）：完全相符 `prtg_capacity_admission_plan_v1`、`prtg_capacity_reservation_v1`、`prtg_profile_transport_capacity_v1`、
  `prtg_snapshot_capacity_evidence`、`prtg_qualification_capacity_pilot_v1`、`prtg_historic_admission_v1`、`prtg_channel_discovery_jobs_v1`、`prtg_disk_semantic_evidence`、
  `prtg_disk_verification_results`、`prtg_sensor_timeline_progress_v1`、`prtg_silent_presence_cursor`、`prtg_trusted_profile_refresh_v1`、`prtg_trusted_sampling_strategy_v1`、
  `prtg_resource_pressure_replay_host_cursor`、`prtg_resource_generation_revision`、`mail_urgent_retry_cursor_v1`；前綴 `prtg_timeline_`、`prtg_trusted_sampling_binding_`、
  `prtg_trusted_sampling_profile_`、`prtg_profile_page_`、`prtg_trusted_profile_refresh_proof_`、`prtg_resource_identity_`、`prtg_resource_authority_host_`、
  `prtg_resource_observation_host_`、`prtg_resource_pressure_modes_`、`prtg_resource_pressure_hints_`、`prtg_resource_formal_episodes_`、`prtg_resource_pressure_replay_progress_`、
  `prtg_silent_presence_`、`prtg_formal_mail_claims_v2_`、`prtg_formal_mail_claims_v3_`、`prtg_qualjob_`、`prtg_acceptance_labels_`。升級前先備份資料庫。
- `prtg_backfill_watermark`（單一物件型，`PrtgBackfillWatermarkStore`）：全量回填完成水位（docs/PRTG-SPEC.md §5），零 DDL 異動。

### 表與欄位

```
lf_prtg_devices                                      -- PRTG device 結構鏡像
  objid            bigint PK                          -- PRTG 指定的 device 識別（外部主鍵，不自增）
  name             nvarchar(255) NOT NULL
  group_path       nvarchar(512) NOT NULL             -- PRTG 群組路徑
  ip               nvarchar(64) NULL                  -- PRTG 的 host 欄（IP 或主機名稱），主機對應的比對來源
  tags             text NULL                          -- PRTG 標籤原文
  status           nvarchar(64) NULL                  -- PRTG 狀態字串原樣
  dependency_objid bigint NULL                        -- PRTG 相依物件識別
  paused           bool NOT NULL
  synced_at        timestamp NOT NULL                 -- 最近一次結構同步刷新時間（同步成功後刪除本趟沒刷新到的列）
  created_at       timestamp NOT NULL
```

```
lf_prtg_sensors                                      -- PRTG sensor 結構鏡像（只含取數範圍內裝置）
  objid            bigint PK                          -- PRTG 指定的 sensor 識別（外部主鍵，不自增）
  device_objid     bigint NOT NULL                    -- 所屬 device；不設資料庫 FK
  name             nvarchar(255) NOT NULL
  sensor_type      nvarchar(128) NOT NULL             -- PRTG sensor 類型
  tags             text NULL
  unit             nvarchar(64) NULL                  -- 數值單位
  status           nvarchar(64) NULL
  thresholds_json  text NULL                          -- （用途待補）現行同步一律寫 NULL，程式內沒有讀取端
  dependency_objid bigint NULL
  paused           bool NOT NULL
  category         nvarchar(64) NULL                  -- 語意分類（traffic／disk／cpu／memory／availability／hardware）
  category_source  nvarchar(16) NULL                  -- 分類來源；auto＝由 type 對照表判定，非 auto 的人工值不被覆蓋
  synced_at        timestamp NOT NULL
  created_at       timestamp NOT NULL
```

```
lf_prtg_state_changes                                -- PRTG sensor 狀態變更與訊息
  id               bigint PK IDENTITY
  sensor_objid     bigint NOT NULL                    -- 不設資料庫 FK
  changed_at       timestamp NOT NULL                 -- 狀態變更時間（本地時間）
  status           nvarchar(64) NOT NULL
  prev_status      nvarchar(64) NULL                  -- 變更前狀態
  message          text NULL                          -- PRTG 訊息原文
  quality          nvarchar(16) NOT NULL              -- 資料品質（ok／paused／unknown／nodata／untrusted／sampled／observed；observed 是依現況對帳補上的狀態列）
  created_at       timestamp NOT NULL                 -- 寫入時間；保留期清理依這一欄
```

```
lf_prtg_values                                       -- PRTG 每小時聚合數值
  id               bigint PK IDENTITY
  sensor_objid     bigint NOT NULL                    -- 不設資料庫 FK
  period_start     timestamp NOT NULL                 -- 小時起點（本地時間）
  avg_value        float NULL
  min_value        float NULL
  max_value        float NULL
  coverage         float NULL                         -- 該小時資料涵蓋率（百分比）；sampled 列為實得樣本數 ÷ 期望樣本數 × 100
  quality          nvarchar(16) NOT NULL              -- 資料品質，值域同 lf_prtg_state_changes.quality
  created_at       timestamp NOT NULL                 -- 寫入時間；保留期清理依這一欄
  UNIQUE (sensor_objid, period_start)
```

```
lf_prtg_sampled_batches                              -- 快照 sampled 整批提交的冪等識別（與數值同交易寫入）
  batch_id         nvarchar(36) PK                    -- 批次 GUID 字串
  created_at       timestamp NOT NULL                 -- 保留期清理依這一欄
```

```
lf_prtg_value_fill_attempts                          -- 數值補抓詢問紀錄（每個 sensor 日最後一次；本站台的作業狀態，不進診斷資料傳輸）
  sensor_objid     bigint PK
  day              timestamp PK                       -- 資料日（本機 00:00）；保留期清理依這一欄
  asked_at         timestamp NOT NULL                 -- 詢問時刻（本機時間）
  result           nvarchar(16) NOT NULL              -- filled／still_short／rejected
  day_settled      bool NOT NULL                      -- 詢問時該日是否已全日結算
  usable_before    int NOT NULL
  usable_after     int NOT NULL
```

```
lf_prtg_host_map                                     -- PRTG device 對主機的按日映射
  map_date         date PK
  device_objid     bigint PK                          -- 與 map_date 組成主鍵
  ip               nvarchar(64) NULL                  -- 比對當下 device 的位址
  host_id          bigint NULL                        -- 對應到的主機；ok 以外的狀態可為 NULL
  host_name        nvarchar(255) NULL
  map_status       nvarchar(16) NOT NULL              -- ok／conflict／unmatched
  note             nvarchar(512) NULL                 -- 對應結果的白話說明（共用 IP、主機名稱不符等）
  created_at       timestamp NOT NULL                 -- 保留期清理依這一欄
```

```
lf_prtg_manual_map                                   -- 人工指定的 PRTG device 對主機（長期有效，不按日）
  device_objid     bigint PK                          -- PRTG 指定的外部主鍵，不自增
  host_id          bigint NOT NULL
  created_by       nvarchar(64) NULL                  -- 建立者帳號
  note             nvarchar(512) NULL
  created_at       timestamp NOT NULL
```

```
lf_prtg_ip_excludes                                  -- 人工指定的 IP 排除清單（長期有效，不按日）
  ip               nvarchar(64) PK
  note             nvarchar(512) NULL
  created_by       nvarchar(64) NULL                  -- 建立者帳號
  created_at       timestamp NOT NULL
```

```
lf_prtg_scope_purge_jobs                             -- 取數範圍外清除作業的耐久預覽／接受與批次進度
  job_id           nvarchar(36) PK                    -- 耐久預覽／作業識別
  actor_id         bigint NOT NULL                    -- 操作者
  parent_job_id    nvarchar(100) NULL                 -- 自動作業的父作業
  previous_job_id  nvarchar(36) NULL                  -- 先前的部分完成作業
  source           nvarchar(24) NOT NULL              -- 入口種類
  status           nvarchar(24) NOT NULL
  active_owner     nvarchar(24) NULL                  -- 僅執行中作業持有的全域執行槽，其餘為 NULL
  lease_expires_at_utc timestamp NULL                 -- 執行槽租約到期時間
  keep_set_json    text NOT NULL                      -- 固定的保留集合
  candidate_sensor_ids_json text NOT NULL             -- 固定的候選 sensor 集合
  scope_fence_json text NULL                          -- 來源版本柵欄
  scope_fingerprint nvarchar(128) NOT NULL
  accepted_at_utc  timestamp NOT NULL                 -- 伺服器接受時間
  updated_at_utc   timestamp NOT NULL
  values_watermark bigint NOT NULL                    -- 接受邊界：此後新增的數值列不加入舊確認
  state_changes_watermark bigint NOT NULL
  values_cursor    bigint NOT NULL                    -- 分批刪除游標
  state_changes_cursor bigint NOT NULL
  candidate_values bigint NOT NULL                    -- 候選列數
  candidate_state_changes bigint NOT NULL
  deleted_values   bigint NOT NULL                    -- 本作業已刪列數
  deleted_state_changes bigint NOT NULL
  remaining_values bigint NOT NULL                    -- 剩餘列數
  remaining_state_changes bigint NOT NULL
  otherwise_removed_values bigint NOT NULL            -- 被其他流程刪除的列數
  otherwise_removed_state_changes bigint NOT NULL
  counts_reconciled bool NOT NULL                     -- 計數是否已核對
  monitored_devices int NOT NULL                      -- 監看裝置數基準
  permission_revision bigint NOT NULL                 -- 接受當下的權限版本
  auth_fingerprint nvarchar(128) NULL                 -- 授權／救援設定指紋
  stop_reason      text NULL
  revision         bigint NOT NULL                    -- EF 並發權杖
```

- `lf_prtg_observations`：已移除。`SchemaUpgrader.DropTableIfExists` 在既有 DB 冪等刪除殘留表（索引隨表移除；SQL Server 走 `OBJECT_ID` 判斷，未在真實 SQL Server 驗證）。
  **升級前備份**。診斷匯出不再含 `Observations` 區段，舊包匯入照驗不寫入；舊版站台匯不進新版匯出的包（docs/PRTG-SPEC.md §10）。
  已停寫的欄位（`lf_top_issues.prtg_message_status_semantic_version`／`prtg_message_time_fingerprint`、`lf_prtg_values.trust_version`／`trusted_proof`）保留不 DROP COLUMN。
- `lf_issue_cases.prtg_evidence_json`：案件的最小 PRTG 證據；父分析精簡或重建後仍可查。
- `lf_daily_records.risk_projection_version`、`risk_review_status`、`original_risk_content_json`：歷史弱佐證重評（`PrtgRiskProjectionStore`）的投影版本與原始判定。
- `lf_daily_records.write_revision`：bigint 併發權杖，SaveChanges 以原修訂比對並遞增；詳情精簡也推進修訂，過期讀改寫以 `DbUpdateConcurrencyException` 拒絕。
- `AttachPrtgFindings` 只在重新查證父列不存在時把 `DbUpdateException` 降級成未追加，其他寫入錯誤向上傳遞並回滾。

### 快照待寫 journal

`Storage:DataRoot/pending/prtg-snapshot` 的 generation／segment journal（`PrtgSnapshotJournal`）是 SQL 不可用期間的恢復佇列：每批追加變更與固定 ID 待寫批次，
flush 後發布具校驗的 manifest，SQL 提交後才確認；重播沿用 `lf_prtg_sampled_batches` 的 ID 不重複加權。上限 20 萬列／64 MiB；超過 30 日或損壞時保留檔案並停止新採集；資料庫識別不符時，沒有 30 日期限內的樣本就自動搬到 `pending/prtg-snapshot-archive/` 後重新開始，有期限內樣本則停止並由 PRTG 維護頁手動封存（PRTG-SPEC §3b）。
有效舊 `checkpoint.json` 先驗 checksum 再原子遷移。`.lock` 以 OS 獨佔開檔（`FileShare.None`）保護工作者生命週期，勿手動刪鎖；取不到鎖時該輪不採集並顯示原因，下一輪再試。

### PRTG 隔離診斷傳輸

```
lf_prtg_transfer_sessions                            -- 診斷包傳輸工作（時間欄存 UTC ticks，bigint）
  transfer_id      guid PK
  owner_id         nvarchar(128) NOT NULL             -- 建立者身分雜湊（使用者 id＋是否站台管理員＋帳號）；續傳與匯入只允許同一人
  scope_hash       nvarchar(64) NOT NULL              -- 建立當下的 PRTG 範圍版本與可見裝置清單雜湊；不同就拒絕續傳
  source_identity_hash nvarchar(64) NOT NULL          -- 建立當下的 PRTG 網址、啟用狀態與監看政策雜湊；不同就拒絕續傳
  declared_bytes   bigint NOT NULL                    -- 宣告的套件大小
  chunk_count      int NOT NULL                       -- 宣告的片段數
  package_sha256   nvarchar(64) NOT NULL              -- 套件雜湊
  received_bytes   bigint NOT NULL                    -- 已接受的位元組
  received_chunks  int NOT NULL                       -- 已接受的片段數
  state            nvarchar(24) NOT NULL              -- receiving／validating／validation-failed／complete／abandoned
  version          bigint NOT NULL                    -- 併發權杖
  active_write_id  guid NULL                          -- 進行中的寫入工作
  active_write_bytes bigint NOT NULL                  -- 進行中寫入的記憶體保守預留量（宣告本文的 4 倍），不是請求位元組數
  active_write_until_utc bigint NULL                  -- 寫入保留到期時間
  lease_owner      nvarchar(128) NULL                 -- 驗證／匯出租約持有者
  lease_until_utc  bigint NULL                        -- 租約到期時間
  result_manifest_json text NULL                      -- 驗證結果清單 JSON（有大小上限）
  failure_code     nvarchar(64) NULL                  -- 驗證失敗代碼
  created_at_utc   bigint NOT NULL
  updated_at_utc   bigint NOT NULL
  completed_at_utc bigint NULL
  abandoned_at_utc bigint NULL
  cleanup_after_ordinal int NOT NULL DEFAULT -1       -- 清理游標：已刪到的片段序號
```

```
lf_prtg_transfer_chunks                              -- 診斷包原始片段
  transfer_id      guid PK                            -- FK → lf_prtg_transfer_sessions
  ordinal          int PK                             -- 片段序號，從 0 起
  payload          varbinary NOT NULL                 -- 原始片段（至多 4 MiB）
  byte_length      int NOT NULL                       -- 片段位元組數，與 payload 長度一致
  sha256           nvarchar(64) NOT NULL              -- 片段 SHA-256
  accepted_at_utc  bigint NOT NULL                    -- 接受時間（UTC ticks）
```

`lf_prtg_transfer_sessions` 保存 owner／scope／source 雜湊、宣告大小、套件雜湊、狀態、租約／版本、接收量與清理游標；`lf_prtg_transfer_chunks` 以（工作, ordinal）為鍵保存 ≤4 MiB 原始片段與 SHA-256。
共用記憶體帳本 256 MiB（上傳按片段四倍、驗證 16 MiB、匯出 128 MiB）。清理 complete 7 日、abandoned／validation_failed 1 日，每分鐘最多 16 工作各 8 片，游標耐久保存。

### 主機日風險報告的耐久待補

`DailyAnalysisRecord.RiskReportPending` 獨立於 `AiPending`；`AttachDailyRiskReport` 在同一 Serializable 交易驗證精確 RecordId 與報告輸入指紋、upsert `lf_reports` 並更新父列、清除待補。
恢復 worker 沿共用工作 gate 每頁最多補四份報告，只用保存的父紀錄，不重抓來源。

### PRTG 人工對應的外部主鍵

`lf_prtg_manual_map.device_objid` 是 PRTG 指定的外部主鍵（ValueGeneratedNever）。舊結構錯設 IDENTITY 時，`SchemaUpgrader` 以 app lock 序列化後保留全部資料重建並雙向核對；非標準結構拒絕升級並保留原資料。

### NetIQ 最新取數嘗試帳本

NetiqSourceAttempt 使用既有 lf_log_lines，log_key 為 netiq_hostday_attempt_yyyyMMdd_HOSTID，正常狀態更新覆寫最新列，不為每次嘗試追加歷程；既有多列按最大 seq 判最新。Receipt 含 RunId、HostId、來源主機日、running／success／partial／retained-incomplete／failed／stopped 及 UTC 嘗試時間。execution strategy 每次重試新 context，Serializable 交易按 500 個鍵分批，舊 RunId／同輪舊時間不得覆盖新嘗試。讀取每來源日一個 grouped-max SQL，最多 10,000 主機再加一列檢超限；本文最多 4,096 字元，SQL 先投影有限前綴及原長度，未知／超大／損壞拒絕。寫入時某主機日的最新一列損毀（超大、無法解析、主機或日期對不上、狀態未知）只影響該主機日：記警告並以本次回執覆寫同一列（累計截斷／重查計數從本次重新起算），同批其餘主機照常寫入，讀取端因此不會被該列擋住。呼叫端（`NetiqPipelineService.TryRecordAttempt`）對帳本寫入失敗只記警告，不把整台 Sentinel 記成失敗，也不重複計入已分析主機日的失敗。不新增 Daily 父列，也不代替父資格。

RetentionPruner 按 key 的来源主機日與 RetentionDays 清理，不依 CreatedAt 判保留期；每批 5,000、單輪最多 200,000，剩餘留後續輪次。更新與讀取保留原 NetIQ 判定內容、案件與人工回覆，父日的 LatestNetiqAttemptStatus 同步標示失敗或 retained-incomplete，使正式補強 consumer 等待。狀態帳本的 3,000 主機 provider 驗證不代表完整 PRTG 容量／180日保留通過。

NetIQ 回執與既存父紀錄的資格失效由 RecordBatch 在同一 Serializable 交易提交，整筆交易在 execution strategy 內以新 context 重試。只處理已接受的新嘗試；500 個鍵分批回執，父列以 RecordId keyset 每頁 16 筆投影 scalar metadata，既存 ContentJson／OriginalRiskContentJson 不由 reader 回傳，SQLite json_set／SQL Server JSON_MODIFY 在資料庫內更新兩個嘗試欄位並以 WriteRevision 守門，任一後續 chunk 失敗回滾全部先前寫入。success 回執不修改父資格，必須由成功完整分析替換父列；stopped 回執將父資格標為 failed，沿用 MissingOnly 重試判斷。只更動 LatestNetiqAttemptStatus／AtUtc 與 WriteRevision，保留既有風險、案件與人工處置。

更新前核對有效 JSON object、0–3 的 numeric LogSource 及來源／嘗試欄位無重複鍵；損壞或歧義時整輪回滾。EF Raw SQL 的 JSON literal 大括號先作 composite-format escaping，status／UTC O-format 時間及 key／revision 均用參數。保留未知欄位及原始風險 payload；SQLite engine 仍會在行程內解析完整 JSON，因此此投影不能替代 N6 固定全負載的 ≤1GiB 額外記憶體驗收。

### PRTG 範圍清除作業

`lf_prtg_scope_purge_jobs` 由既有 `LfDbContext`／`SchemaUpgrader` 建立與冪等補欄，SQLite／SQL Server 保持相同語意。欄位見上方「表與欄位」的區塊；字串及UTC日期依現有 provider 映射，所有計數／watermark／cursor／revision 為64位整數。

`UX_lf_prtg_scope_purge_active_owner` 對非NULL執行槽唯一，`IX_lf_prtg_scope_purge_status` 索引狀態／更新時間；values與state_changes各新增 `(sensor_objid,id)` 清除索引。scope gate使用既有 `prtg_scope_revision` blob；每批的刪除、游標、進度及完成時基準同交易提交，並鎖定範圍／權限相依版本。不能以租約時間或記憶體 IsRunning 取代持久所有權。
