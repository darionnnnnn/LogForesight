# LogForesight.Web 開發規格文件

> 除非必要否則不要讀取 docs/archive/ 內容，避免浪費 token。
>
> 本文件是 Web 查詢/維護介面的現況規格：架構、分層、驗證授權、API 慣例、前端慣例、
> 頁面規格、CSV 匯入、稽核。資料表欄位級設計以 [DB-SPEC.md](DB-SPEC.md) 為準（本文件新增的表在
> 第 10 節補齊欄位定義，同樣遵守 DB-SPEC 的雙 DB 可移植規則）；規則庫的 DB 映射見
> [RULES-SPEC.md](RULES-SPEC.md)。
>
> 專案：`LogForesight.Web`（.NET 10 MVC）。

## 1. 技術決策總表

| # | 決策 | 內容 |
|---|---|---|
| 1 | UI 框架 | Bootstrap 5 為**基底**（柵格/元件/可及性行為）；頁面外觀採功能取向的自訂設計層，**不受限於 Bootstrap 預設風格**（§8.2） |
| 2 | JavaScript | **原生 JS（ES Modules）**，不使用 jQuery；範本附帶的 jquery / jquery-validation lib 移除 |
| 3 | 主色調 | `#0d6efd`（即 Bootstrap 5 預設 primary；設計 token 與輔助色規範見 §8.2） |
| 4 | 設計原則 | 使用者便利性優先、維護成本最小化（詳見 §8.6 的具體規範，不是口號）；視覺設計服務於「快速抓到問題」（§8.2 視覺層級三原則） |
| 5 | 資料傳遞 | **View 不經 Model 傳資料**：MVC Controller 只回傳頁面殼（View），資料一律由前端 fetch 呼叫 API Controller 取得（JSON） |
| 6 | 分層 | Controllers / Models / Services / Repositories / Auth / Filters / Configuration（§4） |
| 7 | 授權 | Cookie 驗證（登入 cookie 識別身分、逐請求驗證）＋ ActionFilter（能力檢查）＋ Service 層（資料範圍過濾），三層各司其職（§6、§7） |
| 8 | 驗證方式 | **內建 Cookie Authentication，票證存放於 HttpOnly Cookie**（不放 localStorage，決策理由見 §6.1） |
| 9 | 組態 | 全部參數集中 `appsettings.json`，程式以強型別 `WebAppSettings` 類別取得（§5） |
| 10 | DI | 內建 DI 容器，介面註冊表見 §4.3；一律建構式注入，不用 Service Locator |
| 11 | 圖表套件 | **Chart.js v4（MIT）**，自架於 wwwroot/lib、經 `core/charts.js` 單點包裝（選型評估與排除清單見 §8.3） |
| 12 | 報表原則 | 主管報表以圖表/統計呈現、**排版優先**；所有圖表元素可點擊下鑽到實際項目（§8.4、§9.6） |

沿用前期規劃已定案的決策（不再重述理由）：群組制授權（使用者群組↔主機群組多對多）、
角色四種（user/dev/manager/admin，能力聯集）、負責人與處理人分離（僅 admin 可指派）、
規則四層保護（builtin 可改可停可回復不可刪）、負責人 CSV 匯入（預覽後 all-or-nothing 套用）、
全系統操作稽核（含登入登出）、儲存層單一介面（webdata 各 store 業務邏輯與後端無關，透過
`EfJsonBlobStore`/`EfJsonLogStore` 走 SQL；`Storage.Type` 為 Sqlite／SqlServer 二選一，見 §10.5）、
不做自由文字搜尋。

## 2. 系統全貌

```mermaid
flowchart LR
    subgraph WEB["LogForesight.Web"]
        VIEW["Views（頁面殼）"] -->|fetch| API["API Controllers"]
        API --> SVC["Services（業務規則）"]
        SVC --> REPO["Repositories（資料存取）"]
        SCHED["排程／立即執行"] --> ORCH
    end
    subgraph CORE["LogForesight.Core（共用類別庫）"]
        ORCH["AnalysisOrchestrator<br/>（每日分析／體檢／權限監控）"]
        IFACE["儲存介面 IXxxStore"]
        MODELS["資料模型"]
    end
    REPO --> IFACE
    ORCH --> IFACE
    IFACE --> SQL[("Sqlite（測試/開發，預設）<br/>SqlServer（正式，2000 台量級）")]
```

- **唯一的執行單位是 LogForesight.Web**：排程／立即執行呼叫 Core 的 `AnalysisOrchestrator`
  （每日分析／體檢／權限監控），與查詢/維護介面同一個部署單位。
- **Web 不直接碰檔案或 DB**：只透過 Core 的儲存介面，Web 程式碼對後端無感知——
  現只有 Sqlite／SqlServer 兩個 SQL provider（見 §10.4／§10.5）。

## 3. SOLID 對應（設計自查表）

| 原則 | 本專案的落實方式 |
|---|---|
| **S** 單一職責 | Controller 只做「HTTP ↔ DTO 轉換與呼叫 Service」，不含業務邏輯；Service 只做業務規則，不碰 HttpContext；Repository 只做資料存取，不做授權判斷。稽核、授權、例外處理各自是獨立的 Filter/Middleware，不散落在各 Action 內 |
| **O** 開放封閉 | 儲存後端以 `Storage.Type` 切換實作、不改呼叫端（Strategy + Factory）；驗證方式以 `IAuthenticationProvider` 抽換（Stub → AD/Windows）；新增角色能力只改 `RoleCapabilityMap` 一處 |
| **L** 里氏替換 | Sqlite 與 SqlServer 實作必須通過**同一組合約測試**（DB-SPEC 一致性機制 #3），語意寫在介面註解，實作不得偏離——替換 provider 不允許行為差異 |
| **I** 介面隔離 | 有測試假件依賴的儲存介面按聚合根拆分（`IUserStore`、`IKnownIssueRuleStore`…），不做一個巨型 `IRepository`；讀寫需求差異大的（分析紀錄）維持既有的 Reader/Writer 分離；單一實作且測試不需要假件的（`AuditLogStore`、`BatchRunStore`…）直接依賴具體類別，不留只有一個實作的抽象層 |
| **D** 依賴反轉 | Service 依賴抽象（保留下來的介面，或本身就穩定的具體類別）而非拼裝細節；`EfJsonBlobStore`/`EfJsonLogStore` 是儲存層唯一的底層實作，定義與實作都在 Core，依賴方向永遠指向抽象。Controller 與 Service 全部建構式注入 |

**審查基準**：PR 審查時對照此表；違反任一條需在 PR 說明中給出理由。

## 4. 專案結構與分層

### 4.1 資料夾結構

```
LogForesight.Web/
├── Program.cs                    -- 組態載入、DI 註冊、middleware 管線（保持薄，註冊邏輯抽到擴充方法）
├── appsettings.json
├── Configuration/
│   └── AppSettings.cs            -- 強型別組態 WebAppSettings（§5）
├── Controllers/
│   ├── PagesController.cs        -- MVC：只回傳 View() 頁面殼，一頁一 Action，無資料邏輯
│   └── Api/                      -- API：[ApiController]、[Route("api/...")]、只回傳 JSON
│       ├── AuthController.cs／AiController.cs
│       ├── DashboardController.cs／ScheduleController.cs／HealthController.cs
│       ├── RecordsController.cs／HandlingController.cs／HandlersController.cs
│       ├── HostsController.cs／IssueOwnersController.cs
│       ├── RulesController.cs
│       ├── AdminController.cs／SettingsController.cs／DisplaySettingsController.cs -- 使用者/群組/授權/設定維護
│       ├── ImportsController.cs
│       ├── HelpController.cs／SetupController.cs
│       └── AuditController.cs
├── Models/
│   ├── Dto/                      -- API 請求/回應物件（依 Controller 分子資料夾）
│   └── ApiResponse.cs            -- 統一回應信封（§7.2）
├── Services/                     -- 業務規則層：多數直接是具體類別（如 HandlingService）；
│                                     僅有測試假件依賴的介面（IVisibilityService 等）與其實作同資料夾
├── Repositories/                 -- 資料存取層：目前只有 RecordRepository（分析紀錄查詢，強制套用可見範圍）；儀表板聚合在 DashboardService
├── Auth/                         -- IAuthenticationProvider、StubAuthenticationProvider、CookieSessionEvents（逐請求驗證）、SessionVersionStore、DataProtectionKeyRing、RoleCapabilityMap
├── Filters/                      -- PermissionAttribute/Filter、ApiExceptionFilter
├── Middleware/                   -- CsrfHeaderMiddleware（§6.4）、LegacyAuthCookieMiddleware（清舊名稱 cookie）
├── Views/                        -- 頁面殼（.cshtml 內不寫業務邏輯、不用 ViewModel 帶資料）
└── wwwroot/
    ├── css/                      -- 主題與元件樣式四層：base／components／layout／pages（§8.2）
    └── js/
        ├── core/                 -- api.js（fetch 包裝）、ui.js（toast/modal/表格）、format.js、charts.js（Chart.js 包裝）
        └── pages/                -- 一頁一模組（dashboard.js、records.js…），與 View 一一對應
```

`Controllers/Api/` 共約 45 個控制器，上方僅列代表；完整清單見 `LogForesight.Tests/Fixtures/controller-route-snapshot.txt`。

### 4.2 分層責任邊界（違反即打回）

| 層 | 做 | 不做 |
|---|---|---|
| API Controller | 綁定/驗證 DTO、呼叫單一 Service 方法、回傳信封 | 業務判斷、直接用 Repository、組 SQL/LINQ、純轉譯的 try-catch（交給 ExceptionFilter） |
| Service | 業務規則、授權範圍過濾（呼叫 `IVisibilityService`）、稽核寫入、跨 Repository 組合 | 讀 HttpContext（需要目前使用者時注入 `ICurrentUser`）、格式化顯示文字 |
| Repository | 查詢組合、分頁、對 Core 介面的轉接 | 授權判斷、業務規則 |
| View + JS | 呈現、互動、呼叫 API | 權限判斷邏輯（選單顯示依 `/api/auth/me` 回傳的能力，但**真正的防線在後端**） |

控制器一檔一個、檔名＝類別名；全部 action 的（HTTP 方法、路由、`[Permission]` 能力、匿名、`[RequireViewAll]`、`[SkipDataVersionBump]`）由 `ControllerRouteSnapshotTests` 對基準檔守門，沒有 `[Permission]` 的控制器必須列在該測試的白名單並附理由。全站 PRTG 對應類端點以 `[RequireViewAll]` 宣告，不在 action 內手寫檢查。

### 4.3 DI 註冊表

| 介面 | 實作 | 生命週期 |
|---|---|---|
| `WebAppSettings` | 組態綁定單例 | Singleton |
| Core 各 `IXxxStore`（有測試假件依賴者） | 以 `StorageBackend`（依 `Storage.Type` 建立的單一路由點）的 `Blob`/`LogStore` 組出 | Singleton |
| `IAuthenticationProvider` | `DynamicAuthenticationProvider` 包裝依 `Auth.Provider` 註冊的 fallback（Stub / Ad）——DB 的 AD 設定開啟時改走 DB 動態設定 | Singleton |
| `ISessionSigner` | `CookieSessionSigner`（登入建立 cookie、登出遞增工作階段版號並清 cookie；controller 只依賴這個介面） | Singleton |
| `SessionVersionStore`／`SessionPrincipalFactory` | 工作階段版號的讀寫（一般使用者為 `WebUser.SessionVersion` 加 `user_session_versions` 登出增量，serverAdmin 存 blob `server_admin_session_version`）／cookie 主體的建構 | Singleton |
| `ICurrentUser` | `HttpContextCurrentUser`（自 Claims 讀取） | Scoped |
| `IVisibilityService` | `VisibilityService`（授權主機解析＋每請求快取） | Scoped |
| `IAuditService` | `AuditService` | Scoped |
| 各業務 Service / Repository | 多數直接注入具體類別；僅有測試假件依賴的介面（`IUserStore`／`IHostStore`／`ICsvImporter` 等約 25 個）保留介面 | Scoped |

## 5. 組態（appsettings.json ↔ Configuration/AppSettings.cs）

**appsettings 精簡**：本檔**只保留「站台還沒起來、資料庫還沒連上之前就必須
知道」的啟動與安全前提**，其餘一律以 DB（「系統管理 > 設定」頁）為唯一事實來源——改完即時生效、
不必重啟站台，也不會出現「檔案一份、DB 一份」的漂移。

```json
{
  "Storage": { "Type": "Sqlite", "DataRoot": "", "ConnectionString": "", "SqliteWal": true },  // Type: Sqlite | SqlServer（§10.5）；DataRoot 空＝Web 執行檔目錄
  // PathBase 必須以單一 / 開頭且不含空白、?、#，或留空（IIS 子 Application 不要設）；TrustedProxies 每個元素只接受單一 IP（反向代理叢集逐台列出，不支援 CIDR）；
  // FrameOptions 空字串＝不送 X-Frame-Options；Csp 為 Off | ReportOnly | Enforce（不分大小寫），留空＝Development 用 ReportOnly、其餘環境用 Enforce（§6.5）
  "Server": { "PathBase": "", "TrustedProxies": [], "FrameOptions": "DENY", "Csp": "" },
  // PasswordHash 內含「開箱即可測試」的公開已知測試值（帳號 svc-lfadmin / 密碼 LogForesight-dev）,
  // 正式環境務必以環境變數 Auth__ServerAdmin__PasswordHash 覆寫,且 Provider 改成 Ad。
  // Jwt 區段是登入 cookie 的設定（區段名稱沿用；cookie 由 Data Protection 加密簽章，沒有簽章金鑰設定）：ExpireHours＝閒置時限。
  "Jwt": { "ExpireHours": 8, "CookieName": "lf_session" },
  "Auth": {
    // Ad（正式;AD 伺服器設定在設定頁）| Stub（測試,不驗密碼;環境不是 Development 時啟動會被擋下）
    "Provider": "Stub",
    "ServerAdmin": { "Account": "svc-lfadmin", "PasswordHash": "<測試值,對應密碼 LogForesight-dev>" }
  },
  "AllowedHosts": "*"
}
```

**不在 appsettings 的區段與其所在**：

| 原區段 | 現在在哪 |
|---|---|
| `Ai`（位址＋逾時/重試/token/penalty/ExtraRequestFields） | 設定頁「AI 服務」（進階參數在折疊區）→ `SystemSettings.Ai*`；由 `RuntimeSettingsResolver.ApplySystemSettingsOverrides` 套進 `AppSettings`（批次與 Web 互動情境共用同一份解讀） |
| `Permissions:WatchedFolders` | 設定頁「分析參數」→ `SystemSettings.WatchedFolders` |
| `Analysis`（ServerDescription／CheckupIntervalDays／Channels） | 設定頁「分析參數」→ `SystemSettings.ServerDescription`／`CheckupIntervalDays`／`AnalysisChannels` |
| `Import`（MaxFileSizeKb／MaxRows） | 設定頁「分析參數」→ `SystemSettings.ImportMaxFileSizeKb`／`ImportMaxRows`（每次上傳即時讀取） |
| `Ui:DashboardDefaultDays`／`RunMatrixDays` | 程式常數 `DashboardController.DefaultDays`／`RunsController.DefaultRunSummaryDays`（前端本來就明傳期間，這只是 API fallback） |
| `Ui:DefaultPageSize` | **直接刪除**——盤點後無任何消費端（「有設定無行為」是本專案紅線） |
| `Auth:Ldap:Domain` | **退役**：AD 驗證的唯一事實來源是設定頁（`AdAuthEnabled`／`AdServers`）；沒有獨立的 LDAP Provider 類別，`Provider=Ad` 在 AD 未設定時的 fallback 為 `UnconfiguredAdAuthenticationProvider`（回前端的訊息與密碼錯誤相同，真正原因只寫進記錄檔；見 §6.2） |
| `Netiq:DiscoveryClient` | **退役**：由「NetIQ 維護」頁的 `UseOfflineDemoData` 開關決定，僅非 Production 可開 |

> **升級零遷移**：每個新 `SystemSettings` 欄位的程式內建預設值＝原 appsettings 的出廠值，
> 舊部署升級後行為不變，直到管理者主動在設定頁調整。壞值（手改 DB、舊 blob 缺欄位反序列化成 0）
> 由 `RuntimeSettingsResolver` 擋掉並保留出廠值——「0 秒逾時」比不改更糟。

- `Configuration/AppSettings.cs` 的 `WebAppSettings` 是巢狀類別的單一根（`settings.Storage.Type` 這樣取用），
  `Program.cs` 以 `Configuration.Get<WebAppSettings>()` 綁定並註冊 Singleton，任何類別建構式注入取得。
  **不在程式中直接讀 `IConfiguration`**——組態鍵名只存在於 `AppSettings.cs` 一處，改名不會有魔法字串漏網。
  `Storage` 區段的型別 `StorageSettings` 定義在 Core。
- **啟動時驗證**：`WebAppSettings.Validate(strict, environmentName)` 檢查：`Storage.Type` 受支援、
  `Jwt.ExpireHours` > 0、`Storage.DataRoot`（空則取執行檔目錄）目錄存在、
  `Auth.ServerAdmin` 帳號與雜湊非空且雜湊為 PBKDF2 格式、`Server.TrustedProxies` 每項為 IP、
  `Server.PathBase`／`FrameOptions`／`Csp` 值合法；`strict`（環境不是 `Development`）時另擋下公開已知的測試
  PasswordHash 與 `Auth.Provider=Stub`。
  不合格直接 fail fast 拋例外，不讓站台帶病啟動——設定錯誤要顯性化。
- **新增設定必須有消費端**：「有設定無行為」是本專案紅線（無消費端的 `Ui:DefaultPageSize` 即屬此類）。
  新增可調整項目時預設放 DB 設定頁，只有啟動前提才進 appsettings。
- **`Storage.Type` 二選一**（設成其他值啟動即報錯）：`Sqlite`（預設，測試/開發用的單一 `.db` 檔
  真資料庫）／`SqlServer`（正式環境，2000 台量級）。**全部資料**（分析紀錄＋webdata）
  走資料庫。Web 的 `appsettings.Development.json` 同樣預設 `Type=Sqlite`（驗證與正式相同的
  SQL 語意）；正式部署改 `SqlServer`。
- `ServerAdmin.PasswordHash`：**基礎 `appsettings.json` 內含「公開已知」的測試值**
  （帳號 `svc-lfadmin` / 密碼 `LogForesight-dev`），讓開發者 clone 後 `dotnet run` 即可登入測試,不必先做設定。
  這些值會進版控與 GitHub、任何人都看得到,**因此絕不能沿用到正式環境**：正式環境一律用環境變數覆寫
  （`Auth__ServerAdmin__PasswordHash`,或 user-secrets），並把 `Auth.Provider` 改成
  `Ad`（舊值 `Ldap` 視同 `Ad`；`Provider=Stub` 且環境不是 `Development` 時
  啟動 fail fast 的欄杆會擋下帶著測試設定上線的失誤）。
  想覆寫本機測試值可用 `appsettings.Development.json`（gitignore）。
- `Storage.DataRoot`：Sqlite 未設定 `ConnectionString` 時預設 `.db` 檔所在的目錄，也是診斷 log 等產出檔案的位置；
  空＝Web 執行檔目錄（`AppContext.BaseDirectory`），不依環境另行推算。SqlServer 或自訂連線字串時資料不在此目錄。

## 6. 身分驗證

### 6.1 決策：內建 Cookie Authentication，票證放 HttpOnly Cookie

- **瀏覽器（View→API）**：登入成功後以 ASP.NET Core 內建 Cookie Authentication 建立登入 cookie
  （名稱 `lf_session`，**HttpOnly、SameSite=Strict**，`Secure` 見下）。票證由 Data Protection 加密簽章，
  前端 JS **接觸不到**（HttpOnly），fetch 同源自動帶上，避免 localStorage 存放的 XSS 竊取面。
  View（MVC 頁面殼）與 API 走同一張 Cookie、同一套驗證管線——頁面殼本身也要求已驗證
  （未登入直接 302 到登入頁，而不是空殼進來再被 API 401）。沒有 bearer 用戶端，不接受 `Authorization` 標頭。
- **建議以 HTTPS 提供服務**；內網自簽或企業 CA 憑證皆可。Cookie 的 `Secure` 旗標**跟隨請求**
  （`CookieSecurePolicy.SameAsRequest`，另認反向代理的 `X-Forwarded-Proto: https`，`Auth/SessionCookie.cs`），不是寫死 `true`：
  寫死時 HTTP 部署下瀏覽器會**靜默丟棄** Set-Cookie，症狀是登入 API 其實回 200 成功、使用者卻被
  轉址打回登入頁，畫面與記錄檔都沒有任何錯誤訊息——那是最難查的一種失敗。
- **閒置時限與背景輪詢**：cookie 滑動延長，但執行告示、徽章、執行紀錄頁的狀態輪詢、作業進度輪詢（PRTG 回填、探測、結構同步，NetIQ 探測與匯入）這類背景輪詢請求帶 `X-Lf-Background: 1`（`api.get(..., { background: true })`），
  `CookieSessionEvents.CheckSlidingExpiration` 對它不續發——前景分頁開著不動也會依閒置時數登出。權限版號變更時的就地更新續發不受影響（背景請求同樣換主體）。
- **Cookie Path** 不寫死：框架依請求的 `PathBase` 設定，站台掛 IIS 子 Application 時 cookie 路徑是該前綴
  （同一台主機的正式／測試兩個子站台互不覆蓋）。
- **Data Protection 金鑰環**存在 `{DataRoot}\dataprotection\`（`Auth/DataProtectionKeyRing.cs`），
  應用名稱固定為 `LogForesight`（不隨部署路徑變動）；啟動時建立目錄並限縮權限（Unix 目錄 700、檔案 600；
  Windows 移除繼承、只留執行帳號與 SYSTEM），建不起來就停止啟動。登入 cookie 與 PRTG 分頁游標都靠它。
  **金鑰環遺失的後果只是全員重新登入與舊分頁游標失效，不影響資料，不必備份。**
- **舊名稱 cookie**（`lf_auth`，改用內建驗證前的格式）不被讀成登入；請求帶著它時，`LegacyAuthCookieMiddleware`
  在回應清掉它（根路徑與掛載前綴兩個 Path 都清）。

### 6.2 登入流程與 Claims

```
登入頁 POST /api/auth/login { account, password? }
  → IAuthenticationProvider.AuthenticateAsync(account, password)
      serverAdmin 帳號比對（任何 Provider 下優先檢查，見下方專節）
      Stub 實作：`IUserStore` 的 `users` JSON blob 有該帳號且 active 即通過（password 忽略）——僅供開發/前期測試
      正式：DynamicAuthenticationProvider 依設定頁的 AD 設定（AdAuthEnabled/AdServers）
        bind 驗證；AD 尚未設定時 fallback 為 UnconfiguredAdAuthenticationProvider
  → 成功：查使用者群組 → RoleCapabilityMap 算出能力集合 → 建立登入 cookie（`ISessionSigner.SignInAsync`）
  → 稽核 login / login_failed（§11）
```

**憑證不正確的路徑一律回「帳號或密碼錯誤。」**：查無帳號、密碼錯誤、AD 尚未設定三者
**回同一句**，Provider 回報的具體原因（含 `UnconfiguredAdAuthenticationProvider` 的
「AD 尚未設定」）**只寫進診斷記錄檔，不回前端**——回前端會讓未持有正確憑證的人列舉帳號。
其餘三種失敗另有各自訊息，因為它們**都不是憑證問題**：帳號欄留空（「請輸入帳號。」）、
登入節流（`LoginThrottle`：5 分鐘內同一帳號失敗達 10 次、或同一來源 IP 失敗達 50 次就暫停 5 分鐘，回 429「登入嘗試次數過多，請於 N 分鐘後再試。」，不透露是帳號還是 IP 被擋；serverAdmin 只計帳號維度、不計 IP）、
以及**憑證已驗證通過**之後才可能出現的「此帳號尚未建立於系統中」與「此帳號已停用」——
後兩者要先通過 AD 驗證才看得到，對沒有正確密碼的人不構成列舉管道，
訊息說得明確才能讓當事人知道該找誰。
因此「AD 未設定」與「密碼打錯」在登入頁上**看起來完全一樣**；
管理者要分辨，看「系統管理 > 設定」的 AD 區塊狀態列（未生效時明說一般帳號一律無法登入），
或看 `logs/web.log`。

**登入結果的記錄檔落點**：serverAdmin 的登入成功／密碼錯誤（`Log.Info`）與鎖定被拒
（`Log.Warn`）都會寫進 `logs/web.log`，一般帳號的 Provider 驗證失敗亦然；
記錄檔只寫帳號與狀態，**不含密碼或雜湊任何片段**。稽核資料庫（`login`／`login_failed`）
仍是另一條獨立的紀錄，兩者都有。

**serverAdmin（本地救援/引導帳號）**：

- `Auth.ServerAdmin` 定義一個**不在 `IUserStore`（`users` JSON blob）** 的本地帳號，密碼由管理單位
  **封存保管並定期變更**。用途：指派/移除 admin 群組成員——解掉「匯入使用者需要 admin、
  admin 又來自匯入」的引導問題，也是日後 **AD 停擺時的救援入口**（不依賴任何 Provider，
  Stub 或 Ad 模式下皆可登入；AD 尚未於設定頁設定時，它是唯一進得來的帳號）。
- **最小授權**：登入後能力僅 `Maintain`＋`ViewAudit`（使用者/群組/主機維護與稽核查閱），
  **不含任何業務資料檢視**——依「設定 admin 角色成員」的用途給權，不是萬能帳號。
  例外：執行紀錄（`api/runs` 的總表、逐日明細、錯誤清單）對 `Maintain` 開放，含主機名稱與執行狀態，
  讓它能確認排程活著；風險日、問題內容與診斷匯出（`RequireViewAll`）仍然進不去。
- **密碼以雜湊存放**（PBKDF2，不存明文——設定檔會進備份/複本，明文密碼會跟著擴散）。
  輪替 SOP：產生新雜湊填入 `PasswordHash` 後重啟站台即可，產生指令
  （`LogForesight.Web.exe --hash-password`）提供；已建立的登入 cookie 受閒置時限與 24 小時絕對上限約束，自然失效。
- **防暴力破解**：serverAdmin 與一般帳號一樣只受下方的登入節流約束（依帳號與來源 IP 計失敗，可在畫面上手動解除），
  不另設第二套鎖定——兩套疊加時，匿名者輸錯幾次就能把 AD 停擺時唯一的救援入口鎖死，而那時沒有其他管理者能登入解除。
  `Provider=Stub` 不驗密碼（見下方「Stub 免密碼」），serverAdmin 直接放行、無密碼可錯、不計失敗。
- 全部操作照常稽核（account=設定的帳號名、user_id NULL）；儀表板登入失敗卡對它的
  失敗嘗試同樣可見。
- 啟動驗證：`ServerAdmin.Account`/`PasswordHash` 為必填（§5），且 `PasswordHash`
  **必須是 `PBKDF2$<iterations>$<salt>$<hash>` 格式**——格式不符（最常見是誤填明文密碼）
  在**所有環境**都 fail fast，訊息指引以 `--hash-password` 產生。這道欄杆存在的理由：
  `PasswordHasher.Verify` 對格式不符的雜湊是**靜默回 false**（設定錯誤不該讓登入端點噴 500），
  沒有啟動驗證的話，症狀會變成「密碼明明對卻一直說錯」且無從查起。

**Stub 免密碼**：測試期間環境不含核心重要
主機，免密碼風險已評估接受。**「免密碼」的界線在後端、不在前端**：`Provider=Stub` 下登入頁
**照常顯示密碼欄，但密碼欄為選填（`login.js` 不設 `required`，留空可送出）**；密碼送到後端後，Stub 模式一律通過密碼
驗證——**不論輸入什麼密碼（含錯誤、留空）都放行**。一般帳號由 `StubAuthenticationProvider.Verify`
恆回 Ok；**本地救援帳號 serverAdmin 同樣一致**：`IdentityService` 把
`IAuthenticationProvider.RequiresPassword` 傳入 `ServerAdminAuthenticator.TryLogin`，為 `false`
（Stub）時不比對密碼直接放行。`Provider=Stub` 且
環境不是 `Development` 時啟動 fail fast（防的是「帶著 Stub 上
正式環境」的失誤，不是測試期的使用）——正式環境強制 Ad（`RequiresPassword=true`），
救援帳號仍走 PBKDF2 密碼驗證與登入節流，這條免密碼捷徑到不了正式環境。

**正式驗證（已定案：AD LDAP）**：`DynamicAuthenticationProvider` 依設定頁的 AD 設定，經 `LdapCredentialVerifier`
以使用者帳密向 AD bind 驗證（AD 未設定時 fallback 為 `UnconfiguredAdAuthenticationProvider`）；
AD 帳戶本身的鎖定依網域原則；Web 端另對登入請求按帳號及可信來源 IP 節流（`LoginThrottle`：5 分鐘滑動窗口內
同一帳號失敗 10 次或同一來源 IP 失敗 50 次即暫停 5 分鐘，計數鍵上限 1 萬個；暫停期間回 429 `rate_limited`），
命中門檻時不呼叫 AD，減少密碼噴灑觸發網域鎖定。
目錄服務無回應時 AD bind 會占住執行緒到逾時，因此**呼叫 Provider 這一步**有並行上限（`DirectoryVerifyGate`：同時 8 個、再排最多 32 個，滿了回 429 `rate_limited`「目錄服務忙碌，請稍後再試。」，不計入失敗節流）；上限不加在端點，serverAdmin 救援帳號不經 Provider、不受影響。迴路位址與未知來源不計入 IP 維度。
救援帳號豁免 IP 維度（不受共用 IP 門檻連坐），只看帳號維度，仍受本身鎖定限制。
帳號一律先經 `AccountNames.Canonical` 正規化（去前後空白、去掉 `DOMAIN\` 網域前綴）：LDAP bind、帳號節流鍵、
使用者查找都用正規化帳號，`CORP\bob` 與 `bob` 是同一個人、同一個節流桶；查找時正規化帳號找不到才退回原字串
（相容既有含 `\` 的本地帳號）。登入請求的帳號與密碼各上限 256 字。登入後導回的 `returnUrl` 只接受站內相對路徑，
含 tab、換行字元或 `//`、`\`、`://` 一律拒絕（`core/safe-return-url.js`）。

登入 cookie 的 Claims（`AuthClaims`）：`sub`（user_id）、`account`、`name`、`cap`（能力字串陣列）、`srvadm`（serverAdmin 標記）、
`pv`（簽發時的 `PermissionVersionStamp`）、`sv`（簽發時的工作階段版號）、`sst`（這次登入的起點，Unix 秒）。
**能力進 cookie、主機授權範圍不進 cookie**——範圍每次請求由 `IVisibilityService` 即時解析。
逐請求驗證在 `CookieSessionEvents.ValidatePrincipal`（細節見 §6.3）。一般使用者的 `pv` 與 `PermissionVersionStamp` 不符時，
重算能力並**就地更新主體**（`ReplacePrincipal`）、續發 cookie（`ShouldRenew`），後段的授權判斷與 `ICurrentUser` 立即讀到新能力；
更新保留原本的 `sst` 與 `sv`。主機停用或合併造成的隱含授權變更也會推進同一權限版本。

**上次登入時間**：登入成功時 `IdentityService` 呼叫 `IUserStore.TouchLogin`，寫入
`user_last_login` blob；讀取時優先使用該 blob，舊使用者資料中的 `WebUser.LastLoginAt` 僅作唯讀
fallback，不再由登入流程寫入。**刻意不併進使用者 blob**——每次登入只改寫 `user_last_login`，
避免改寫 `users` blob 使版本前進、快取在登入尖峰反覆失效。
**刻意不從稽核反推**：稽核有保留天數，到期清理後會變成「登入過卻顯示從未登入」。
serverAdmin 不在 `IUserStore`，沒有這個欄位。

**登入落點**（`AuthController.LandingPathFor`，登入成功且沒有 `returnUrl` 時使用）：有 `Handle`、沒有 `Maintain`／`Assign`／`ViewAll` 的人落到自己的 `/handlers/{userId}`；
有 `DevMonitor`、沒有 `Handle` 也沒有 `Assign` 的人（典型是開發維運）落到 `/runs`；其餘一律落到 `/`。救援帳號（serverAdmin）不適用前兩條，落到 `/`。

### 6.3 逾期與登出

- **閒置時限** `Jwt.ExpireHours`（預設 8 小時，設定鍵沿用；大於 24 時以 24 小時計並在啟動記錄寫一行警告，換算只在 `SessionSettings.EffectiveIdleTimeout`），**滑動延長**：有活動就把到期往後推（過半後的請求續發 cookie），
  閒置超過就登出。**絕對上限 24 小時**（程式常數 `SessionCookie.AbsoluteLifetime`）：不論多活躍，自登入（`sst`）起超過 24 小時一律重新登入。
  不做 refresh token（內網工具，過期重登入即可）。時間取自注入的 `TimeProvider`。
- **逐請求驗證**（`CookieSessionEvents.ValidatePrincipal`，每個請求都跑，serverAdmin 只做第 2、3 項）：
  1. 使用者仍存在且啟用——停用或不存在立即失效，不等 cookie 到期；
  2. cookie 的 `sv` 等於使用者目前的**工作階段版號**——不同即失效；
  3. 超過 24 小時絕對上限即失效；
  4. `pv` 與 `PermissionVersionStamp` 不同——重算能力、就地更新、續發（不是踢出登入：群組編輯很頻繁，不能每改一次就讓全員重登）。
  缺少或無法解析 `sub`／`sv`／`sst` 的 cookie 視為無效。失效時清除 cookie；原因（已停用／已登出／已逾期）記在請求內，
  供下一步的 401 信封顯示。
- **工作階段版號**是使用者層級的登入失效手段：一般使用者的有效版號由 `IUserStore.GetSessionVersion` 取得＝`WebUser.SessionVersion`（隨使用者資料持久化，**重啟不失效**；
  舊資料缺欄＝0，回滾到舊版時只認這個欄位）加上獨立 blob `user_session_versions` 的登出增量（登出是日常操作，不改寫 `users`，
  PRTG 範圍清除作業以 `users` 版本當授權柵欄，不能被登出打斷）；serverAdmin 不在 `lf_users`，版號存 blob `server_admin_session_version`，並加上救援帳號設定的戳記
  （`SessionVersionStore.CredentialStamp`：帳號名稱與密碼雜湊）——改了救援帳號名稱或密碼雜湊並重啟，先前簽發的 serverAdmin cookie 一併失效，這是救援帳密外洩時的撤銷手段。
  登出時遞增（`IUserStore.BumpSessionVersion`／`SessionVersionStore.Bump`，只寫 `user_session_versions`），啟用轉停用時 `UserStore.Upsert` 在 `users` 內遞增 `SessionVersion`
  （停用後再啟用，停用前簽發的 cookie 不復活）；`Upsert` 其餘情況不覆寫此欄。遞增的效果是該使用者**所有裝置**上既有的 cookie 一併失效。
- **未登入的回應**（`CookieSessionEvents.RedirectToLogin`，依路徑區分）：`/api` 回 401 ＋ 信封 error code `auth_expired`
  （不轉址；被拒絕的原因帶進信封訊息），前端攔截後導向登入頁；頁面請求 302 到 `{PathBase}/login?returnUrl=…`
  （`returnUrl` 是站內路徑、不含前綴）。已登入但無權限回 403（`/api` 由狀態碼信封補本文）。
  稽核動作碼 `session_expired` 保留於對照表，目前沒有寫入點。
- `POST /api/auth/logout`：稽核 `logout`、遞增工作階段版號、清除 Cookie。只清 Cookie 不足以阻止已被複製的 cookie 重放，
  遞增版號才讓它在剩餘效期內也失效。

### 6.4 CSRF 防護

SameSite=Strict 已擋跨站帶 Cookie；再加一層防禦深度：`CsrfHeaderMiddleware` 要求所有
**非 GET 的 API 請求**必須帶自訂標頭 `X-Requested-By: LogForesight`（`core/api.js` 統一加上）。
跨站表單無法自訂標頭，兩層皆破才會失守。不用 ASP.NET Antiforgery token（它假設表單 post 模型，
與「全 API」架構不合）。

### 6.5 安全回應標頭與內容安全政策（CSP）

安全標頭由 `SecurityHeadersPolicy.Middleware` 在 `UsePathBase` 之後、所有可能提前結束請求的中介層之前以 `OnStarting` 寫入，
401／403／503 與靜態檔回應同樣涵蓋：`X-Content-Type-Options: nosniff`、`Referrer-Policy: strict-origin-when-cross-origin`、
依 `Server:FrameOptions` 的 `X-Frame-Options`（空字串＝不送）。

**CSP**：`Server:Csp` 三態——`Off`（不送）、`ReportOnly`（送 `Content-Security-Policy-Report-Only`）、`Enforce`（送 `Content-Security-Policy`）；
未設定時 Development 為 `ReportOnly`、其餘環境為 `Enforce`；其他值啟動失敗並點名 `Server:Csp`。政策單行：

`default-src 'self'; script-src 'self' 'nonce-{n}'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; worker-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors {fa}; report-uri {PathBase}/api/csp-report`

- `{n}`：每請求 16 bytes 隨機（base64），存在 `HttpContext.Items`，View 以 `Context.GetCspNonce()` 讀取，同一請求多次讀取同值。
- `{fa}`：`FrameOptions` 為 DENY→`'none'`、SAMEORIGIN→`'self'`、空字串→整條 `frame-ancestors` 省略。
- `img-src` 含 `data:`：bootstrap 的 `data:image/svg+xml` 與品牌 logo（`data:image/png|jpeg;base64`）；`CspPolicyGuardTests` 掃 CSS 守門。
- 反向代理另行加 CSP 時，瀏覽器對多條政策取交集。

**回報端點** `POST api/csp-report`（`CspReportController`）：匿名（`[AllowAnonymous]`、`[SkipDataVersionBump]`），`CsrfHeaderMiddleware` 精確放行此路徑的 POST。
本文最多讀 8,192 bytes（超過回 413、不記錄）；每來源 IP 60 秒 10 次（超過回 429、不記錄；`Connection.RemoteIpAddress` 為 null 時視為 `unknown`，
未設 `Server:TrustedProxies` 時反向代理後的所有請求共用一個額度）。不檢查 Content-Type，依本文形狀解析舊式 `{"csp-report":{…}}`、Reporting API 陣列與單筆物件；
無法解析回 204、不記錄。每筆違規取 document-uri、violated／effective-directive、blocked-uri、original-policy，各截 512 字並把換行與其他控制字元換成空白，
同一「指令＋blocked-uri」60 秒只記一次，以 Info 寫入 `LogForesight.Web.CspReport`（進 web.log）。其餘情況一律 204 不回內容。
計數器為 `SlidingWindowThrottle<TKey>`（鍵數上限 10,000，滿了拒絕新鍵、舊鍵照常計數）：大量不同來源灌滿時，新來源的回報會被 429、新的違規組合不記錄，直到窗口過期騰出位置。

## 7. 授權與 API 慣例

### 7.1 三層授權

| 層 | 機制 | 回答的問題 |
|---|---|---|
| 1. Cookie 驗證 | 內建 Cookie Authentication ＋ `CookieSessionEvents` 逐請求驗證 | 你是誰？（未登入 → 401） |
| 2. ActionFilter | `[Permission(Capability.X)]` 讀 `cap` claim | 你能不能用這個功能？（不足 → 403 ＋稽核 `denied`） |
| 3. Service | `IVisibilityService.GetVisibleHostIds()` | 你能看哪些主機的資料？（查詢一律先過濾） |

```csharp
public enum Capability { ViewAll, Handle, Assign, ConfirmPermission, Maintain, DevMonitor, ViewAudit }

// RoleCapabilityMap（單一事實來源；user 沒有 ViewAll，資料範圍由第 3 層決定）
user    → Handle, ConfirmPermission
dev     → ViewAll, DevMonitor
manager → ViewAll
admin   → ViewAll, Handle, Assign, ConfirmPermission, Maintain, DevMonitor, ViewAudit

[HttpPut("api/records/{id}/handling/assign")]
[Permission(Capability.Assign)]
public Task<ApiResponse<HandlingDto>> Assign(long id, AssignRequest req) => ...
```

`PermissionFilter`（`IAuthorizationFilter`，同步）：能力不足時寫稽核（result=`denied`）；`/api` 路徑回 403 信封，其餘頁面導向 `/access-denied`。
**Service 層的資料範圍過濾是不可繞過的最後防線**：即使某個 API 忘了掛 Filter，
查詢仍只回授權範圍的資料。

**同一個 `[Permission]` 內的多個能力是「任一」，兩個標註疊加是「都要」**——類別層與方法層
不是就近覆寫。代為結案（§9.4b）因此以 `[Permission(Assign)]＋[Permission(Handle)]` 兩個標註
表達「兩者兼具」（實務上即 admin）。統一標記（§9.2）只標 `Handle`，範圍由服務層依是否另具 `Assign` 決定：
具 `Assign` 者不限主機，只具 `Handle` 的主機負責人限自己負責的主機（過濾在 `IssueHandlingCommandService.BulkCloseOwnerScope`，不信任前端），
且不能使用「之後新出現的主機日也自動套用」。

**權限異動的停用主機例外**：持有 `ViewAll` 者在權限異動的清單、單筆確認、批次確認與報告全文看得到停用主機，清單與確認另含已不在主機表的主機（`PermissionChangeService.IsChangeVisible`，四條路徑同一個判定；報告需要主機編號，主機已不在主機表時回 404）——異動是已經發生的事，主機停用不代表不用檢核。其他頁面的「停用主機一律不可見」不變；沒有 `ViewAll` 的人只看可見主機。

**全站管理端點的授權單一出口**：全站 PRTG 對應、IP 排除、回填、搬運、使用效果與校準匯出只問「是否持有 `ViewAll`」（`CurrentUserAuthorization.RequireViewAll`／`HasViewAll`），不比對可見主機集合，停用或合併的主機不影響判定。serverAdmin 沒有 `ViewAll`（只有 `Maintain`、`ViewAudit`），這些端點對它回 403。只回全站計數、不含主機身分的維護端點（`prtg-mirror`、`prtg-estimate`、`prtg-fetch-scope/estimate`）與主機管理（`api/admin/hosts*`）屬 `Maintain` 職責，不在此列；衝突清單 `prtg-host-map` 回傳候選主機身分，屬此列，受限角色在維護頁看到權限說明。

**負責人隱含能力**：是任一**啟用中**主機的負責人時，
`IdentityService.ResolveCapabilities` 聯集 `User` 角色能力（`Handle`＋`ConfirmPermission`），
**不含 `ViewAll`**。理由：負責人匯入（owners.csv）會自動建立沒有群組的帳號，沒有這一段的話
對方登入後看得到自己負責的主機、卻連處理狀態都標不了，被交辦也回覆不了——「有可見範圍
無處置能力」是半套。能力進登入 cookie；負責人變動會推進權限版本，下一次請求重算能力並就地更新
原工作階段的主體（可見範圍則即時生效）。
停用帳號由登入與 `CookieSessionEvents`（逐請求 401）攔截，`UserCapabilityResolver` 本身不檢查停用（見 §6.3）。

**負責人路徑**：第 3 層的授權鏈**擴充為聯集**——
`WebHost.OwnerUserIds` 含此人的（啟用中）主機直接可見，與群組授權同級（整台可見，
不是問題層級的窄授與），`GetVisibleHostIds`／`GetVisibleHostIdsFor` 兩邊同一套規則。
理由：負責人是主機歸屬的第一手資料，改版前卻與部門群組授權完全脫鉤，「這台出事、
負責人卻打不開」是常態，要管理員另外去授權矩陣補一刀才會通。
停用主機與停用使用者的排除優先於本路徑。使用者詳細頁（§9.8a）以
`GetOwnedHostIdsFor`／`GetGroupVisibleHostIdsFor` 兩個投影分別回答「為什麼看得到這台」——
兩條路徑可同時成立，因此是兩顆徽章而不是一個列舉值。

**問題負責人路徑**：第 3 層再擴充一條——`IssueProfile`（blob key `issue_owners`；鍵＝(Source,EventId)，跨主機生效）
指派的負責人，自動取得保留期內出現過該問題之主機的檢視權（`HostVisibilityResolver.
GetIssueOwnedHostIds`，內部呼叫 `IIssueAggregateQuery.HostIdsFor` 反查 `lf_top_issues`），
與主機負責人**同級**（整台可見，非問題層級的窄授與），同樣聯集進 `GetVisibleHostIds`／
`GetVisibleHostIdsFor`，同樣隱含 `Handle`＋`ConfirmPermission`（不含 `ViewAll`，
`UserCapabilityResolver.IsIssueOwner`）。
**問題負責人優先於主機負責人**（不是疊加）：`MailNotificationService.ResolvePerRecipient`
的郵件路由逐主機日判定，該日問題命中規則即通知問題負責人（**可多位**）、不再通知主機負責人；
`DayHandlingCommandService.DefaultHandlerId` 的自動帶入處理人同樣先查問題負責人，但只在
跨命中問題聯集去重後**恰一人**且未停用時帶入，多人不猜、落回主機負責人規則。
管理頁 `/admin/issue-owners`（側欄「系統管理＞問題負責與靜音」，`Maintain`）：
`IssueOwnersController`（`api/admin/issue-owners`）：GET 清單／GET `{source}/{eventId}/mute-history`（靜音歷程）／
GET `recent-issues`（近 30 天出現過的問題選擇器，依主機數排序）／PUT／DELETE `{source}/{eventId}`／
PUT、DELETE `{source}/{eventId}/conclusion`（機房結論）／PUT、DELETE `{source}/{eventId}/mute`（靜音），
寫入走稽核（`IssueOwnerAdminService`）；新增時可從近期問題挑選或手動輸入
(Source, EventId)，編輯時鍵鎖定只能改負責人與備註。
**新增不覆蓋既有設定**：新增時 `PUT` 帶 `isNew: true`，清單上已有這一筆（只有機房結論或靜音的也算）就回 400、什麼都不寫；省略時照舊覆寫。
畫面先擋：下拉標「（已有設定）」，選到或輸入到已有設定的問題時主按鈕停用，並給「開啟現有設定」；已打了備註或勾了負責人時先就地確認「剛輸入的內容不會保留。」。
頁面分兩個分頁（`bindTabs`，hash 同步）：「問題負責」（`#owners`，預設）放負責人清單，「不顯示設定」（`#hidden`）放四種設定的總覽；
總覽打開分頁時才請求 `GET api/admin/issue-owners/hide-summary`，每次打開都重抓。

**機房結論**：`IssueProfile` 額外承載
`ConclusionStatus`（限 `IssueHandlingStatuses` 四種結案態：resolved／wont_fix／
false_positive／known_noise，或 null）＋`ConclusionNote`（設定結論時必填）＋
`ConcludedById`／`ConcludedByAccount`／`ConcludedAt`＋`AutoApply`（bool）。
`IssueCaseCoordinator.AttachNewDay`（批次每天寫入新紀錄後掛接）的完整優先序見 §9.4b「夜間掛接」。
與問題負責與靜音相關的兩層：③ 命中一筆 `AutoApply=true` 的問題負責與靜音結論 → 自動套用該結論，寫入
`IssueHandling{ Status=ConclusionStatus, Note="〔機房結論〕"+ConclusionNote, CaseId=null }`，
稽核動作碼 `HandlingActions.FleetApply`；⑤ 問題負責與靜音有負責人 → 把這台主機掛進負責人的交辦單
（負責人已有此問題的進行中單就掛入，否則建一張 `origin=owner_rule` 的系統交辦單）——問題負責人
即長期負責人。多位負責人時取負載最輕者；停用、無處理能力、暫停接單的負責人不選，全部不可用時落到 ⑥ 自動派工。
**不再打擾**：同主機同問題最近一筆未取消的案件若被以 wont_fix／false_positive／known_noise 結案，
且案件的 `BlocksRedispatch`（`lf_issue_cases.blocks_redispatch`）不是 false，之後再出現不派工
（resolved 除外——修好後再出現是新事件，重新交辦）。`BlocksRedispatch` 的寫入點有三處：靜音代為結案寫 false；
管理者代為結案依請求的 `BlockRedispatch`（結案狀態為已處理時一律寫 false）；待派頁「恢復」寫 false。處理人回覆與升級前的舊資料維持 null，
null 視為擋。它是派工閘門之一，對續掛、負責人、自動派工一律適用（§9.4b）；唯一判定是
`DispatchContext.DismissedKeys`（取自 `DismissedCases`），夜間派工、日層級指派與待派頁的恢復清單共用。不處理類狀態的定義只在 `IssueHandlingStatuses.Dismissals`，資料保留清除不刪這類仍有效的案件（DB-SPEC 資料保留）。
負責人之後被移除時既有案件不回收；已分析過的歷史日子不回頭補建。刻意不寫 `NoiseMark`（避免 `ResolveIssueStatus`
多一個判斷來源）。「解除結論」只清空 `IssueProfile` 上的結論欄位，已寫入的 `IssueHandling`
列不回溯（誠實留痕，不假裝從沒發生過）。
設定入口有二：管理頁本身（`PUT/DELETE /api/admin/issue-owners/{source}/{eventId}/conclusion`）與
問題查詢頁「統一標記」批次結案表單的「之後新出現的主機日也自動套用」勾選（勾選時
`IssueHandlingCommandService.BulkCloseIssue` 呼叫同一個 `IssueOwnerAdminService.
SetConclusion`）——兩個呼叫端共用同一套驗證與 merge 邏輯，不各自重寫一份。

**案件授與**：前面路徑之外、刻意更窄的一條。
被指派為某個問題案件的處理人時，對**該主機的該問題**取得檢視權（`IVisibilityService.GetCaseGrantHostNames`／
`IsCaseGrantOnly`，`EnsureVisible` 放行）——沒有這條路徑，把問題交辦給不在該主機授權範圍內的人
等於白指派（對方打不開）。授與以「**現在或曾經**是處理人」為準，結案後仍看得到自己處理過的東西；
因取消交辦而關閉的案件（`Cancelled`）不算授與，取消後原處理人下一個請求就看不到該主機。改派換掉案件的處理人，
原處理人同樣不再有授與。同一台主機一件取消、一件進行中時仍有授與，且只授與進行中的那個問題。
只授與那個問題，因此 `RecordDetailQueryService` 對這類檢視者**裁剪**：重點問題只留被授與的、
整日敘事（白話總覽四段／關聯訊號／深入分析）清空、報告全文 `GetReport` 回 null
（**回 null 不拋例外**——「詢問 AI」會一併餵報告給模型，拋例外會讓整個對話端點 404）。
`CaseGrantOnly=true` 讓前端顯示「您以案件處理人身分檢視」，處理面板同步收斂成
「只標記自己被交辦的問題」（日層級的推導狀態／負責人／處理人／日狀態表單全部不顯示）。
主機詳情另回 `HostDetailDto.CaseGrantOnly`；案件授與者的時間軸、主機問題摘要、資源觀察及 PRTG 對應區顯示授權範圍說明，不把裁剪後的空集合判作沒有分析資料。主機層 hints／modes／availability／report-pending 仍裁剪，直接 `GET api/host-detail/{hostId}/prtg` 回 403；一般主機授權不受此限制。

**不進一般可見清單**：問題查詢／儀表板／報表的統計語意不變，動線走「我的交辦」與直連
（`HandlerWorkloadDto` 的可見範圍＝檢視者可見主機 ∪ 自己的案件授與）。
授與**按需查**：案件表以 `HasCaseOnHost`／`IssueKeysOnHost`／`HostNamesWithCases` 回答
「這台有沒有我的案件」「我在這台有哪些問題」「我有案件的主機」，含已結案、排除已取消，請求內以主機為鍵快取；
不預先載入使用者全部案件（處理人手上數千台時，每次請求全量讀是秒級成本）。

授與的**實際邊界由兩個咽喉點守住**，缺一不可（放行與裁剪各自寫對、
串起來卻有缺口，是這類授權功能最典型的失敗方式）：

1. **`RecordRepository.GetOne` 一併放行案件授與主機**。它不能只認 `GetVisibleHostIds()`，
   否則 `EnsureVisible` 放行、資料卻查不出來——被指派的人根本打不開自己的問題，整個功能不成立。
2. **`IVisibilityService.GetIssueKeyRestriction(hostId)`：問題簽章白名單**（null＝不限制）。
   放行主機之後，任何「以 issueKey 為參數」的入口都必須先問過它，否則換一個 key 直接打 API
   就能碰到同一天其他不屬於他的問題。套用點：問題層級標記（單筆／批次）、問題歷史
   （`issue-history`）、處理歷程（`GetLogs`，日層級的列一併排除——那是整天的敘事）。
   日層級的狀態與指派則整個拒絕（`DayHandlingCommandService.RequireNotCaseGrantOnly`）：
   他被交辦的是「這台主機的這個問題」，不是這一天。讀取日層級處理狀態（`GET …/handling`）不拒絕
   （處理面板每次載入都先讀它再決定要不要給批次表單），但只回識別與 `canHandle`，整天的狀態、處理人、期限、備註、負責人一律不帶。
   端到端驗收見 `LogForesight.Tests/CaseGrantVisibilityTests.cs`（刻意串真實服務，不用替身）。

**授權測試**（`LogForesight.Tests/Authorization/`）：以 `WebApplicationFactory<Program>` 起真站台（Stub 登入、真的登入 cookie、`PermissionFilter` 與 `VisibilityService`），
六種身分（兩位受限使用者、案件授與者、管理者、serverAdmin、匿名）× 四台主機（含停用）各放獨一無二的哨兵字串：
讀取矩陣斷言受限者對未授權主機直取 404、清單不含哨兵；寫入矩陣斷言被拒且資料前後逐欄相同；角色閘門從每個 action 的 `[Permission]`／`[RequireViewAll]` 推算預期並逐條驗 403；
快取分鍵、匿名端點恰為 6 條、`FallbackPolicy` 要求登入各有守門。涵蓋守門要求每個 action 都在讀取矩陣、寫入矩陣、有能力標註或附理由的豁免清單其中之一——新增端點沒登錄就紅。
這組測試以行程層級環境變數帶站台設定，所在 collection 不與其他測試並行。

**交辦單授權**（§9.4b）：單點函式逐單檢查，可看者＝處理人本人、`Assign`、`ViewAll` 三者之一，
其他人 403（不是 404——單存在但無權）；成員依**檢視者**可見範圍過濾並回 `hiddenMemberCount`。
總覽頁與清單 `Assign` 或 `ViewAll`；建單、追加、改派、批次改派（預覽與套用）、拆單、取消 `Assign`；代為結案 `Assign`＋`Handle`
（兩個標註疊加，理由同統一標記）；立即派工 `Assign`；自動派工開關、問題靜音 `Maintain`；回覆 `Handle`
且只能回覆自己是處理人的單（admin 亦然——代人回覆走代為結案）。

**派工池與暫停接單**：使用者群組旗標 `UserGroup.DispatchPool`（內建群組不可設，前後端皆擋；
群組停用時成員不是候選）與使用者旗標 `WebUser.DispatchPaused`，只影響自動派工與看板建議，
不影響授權。兩個旗標各有專責寫入方法 `SetDispatchPool`／`SetDispatchPaused`，**刻意不走 `Upsert`**：
所有 `Upsert` 呼叫端（編輯、AD 登入同步、批次新增、負責人匯入）都是新建物件只帶部分欄位，
旗標放進 `Upsert` 的逐欄複製會讓「改個顯示名稱」把暫停接單清掉。稽核
`group_dispatch_pool`／`user_dispatch_paused`。

**派工候選人的規則留在 Web**：「看得到哪些主機」與「具不具處理能力」依賴 `RoleCapabilityMap`，
屬 Web 規則。Core 只定義 `IDispatchCandidateSource`，Web 實作在每趟執行前以同一套規則算出候選人快照
（具 `Handle` 者、是否在池、是否暫停、各自可見主機）交給 Core；Core 不得複製可見範圍或能力規則。

**角色與群組的分工**：
不重複，是同一個機制的兩種用途。**角色掛在群組上**（`UserGroup.Role`），使用者藉由加入群組
取得角色，多群組時能力取聯集；群組同時是**可見範圍單位**（只有 `Role=User` 的部門群組進授權矩陣，
ViewAll 角色不列——放進去只會讓人以為那些勾選有意義）。角色回答「能用哪些功能」（第 2 層），
群組回答「能看哪些主機」（第 3 層），拆掉任一邊都表達不了現有語意。群組頁與使用者頁的
分段標題與 popover 就是在畫面上講出這個區別。

**停用主機不在可見範圍**：`Active=false` 的主機
（管理員手動停用或 Sentinel 移除觸發的系統停用）一律排除在 `GetVisibleHostIds()` 之外——
含 ViewAll 分支。其歷史紀錄因此不出現在問題查詢/儀表板/報表的任何計數，資料只留在資料庫，
重新啟用即全部復原；主機管理頁不經此路徑，停用主機本身仍可見可管理。墓碑列（合併來源，
同為 Active=false）的歷史不受影響——經 `RecordRepository.VisibleHostKeys` 從存活主機做別名展開。

### 7.2 API 統一慣例

- 路由：`api/{resource}`，資源複數、動作用 HTTP 動詞表達；非 CRUD 動作用子路徑
  （`POST api/rules/{id}/restore`）。
- **風險日的資源識別＝`{hostId}/{date}` 複合鍵**（如 `api/records/17/2026-07-19`）：處理狀態與歷程
  也以 host+date 為鍵；SQL 的 `record_id` 只是內部主鍵，不暴露到 API。
- **回應信封**（所有 API 一致，前端只寫一次解析邏輯）：

```json
{ "success": true,  "data": { ... }, "error": null }
{ "success": false, "data": null, "error": { "code": "validation_failed", "message": "預計完成日不可早於今天" } }
```

- 錯誤碼固定小寫 snake_case，**唯一登錄處是 `ApiErrorCodes`**（常數＋`Table` 狀態碼對照，表外一律 400）；`Fail(`／`DomainException(` 不得傳字面字串（`ApiErrorCodeGuardTests` 守門）。通用碼：

  | 碼 | HTTP | 用途 |
  |---|---|---|
  | `validation_failed` | 400 | 輸入不合法（表外預設） |

  輸入驗證：請求 DTO 一律放在 `LogForesight.Web.Models*` 命名空間（`[FromBody]` 型別由反射守門檢查），才會套到 `DefaultInputLimitsFilter` 的預設上限（字串 65,536 字、集合 50,000 筆）；驗證屬性沒寫 `ErrorMessage` 時由 `ChineseModelBindingMessages` 補中文預設訊息（含允許範圍，沒有 `[Display]` 時不帶欄位名，`InputValidationCoverageGuardTests` 檢查涵蓋）。
  | `auth_failed` | 401 | 登入帳密錯誤 |
  | `auth_expired` | 401 | 登入逾期 |
  | `forbidden` | 403 | 沒有權限 |
  | `name_taken` | 400 | 新增主機時名稱已被使用（已存在、已停用、已併入）；主機表單把訊息標在名稱欄位 |
  | `not_found` | 404 | 資源不存在（含 `/api` 下找不到的路由） |
  | `method_not_allowed` | 405 | 該路由不支援這個 HTTP 方法 |
  | `payload_too_large` | 413 | 請求本文超過上限 |
  | `unsupported_media_type` | 415 | 請求的內容格式不受支援 |
  | `conflict` | 409 | 樂觀鎖衝突（系統設定、規則、使用者與主機的 `version` 比對，`ConcurrentUpdateException`）、執行互斥、同一批 NetIQ 掃描結果已匯入過而內容不同 |
  | `scope_purge_busy` | 409 | PRTG 範圍外清除作業佔用範圍寫入（`PrtgScopePurgeBusyException`）；與版本衝突分開，畫面照後端訊息顯示、不叫人重新載入 |
  | `rate_limited` | 429 | 登入嘗試或 AI 使用太頻繁，回應帶 `Retry-After` |
  | `server_error` | 500 | 未預期例外 |
  | `service_unavailable` | 503 | 升級遷移進行中，寫入暫停 |
  | `ai_unavailable` | 503 | 詢問 AI：AI 未設定，或連線失敗後的冷卻期間 |
  | `ai_queue_full` | 503 | 詢問 AI：執行與等待的名額都滿了 |
  | `ai_question_pending` | 409 | 詢問 AI：同一個人還有一題在處理中 |
  | `upstream_timeout` | 503 | 外部服務（AI、PRTG、Sentinel）逾時 |
  | `platform_unsupported` | 501 | 本平台不支援該功能（非 Windows 的 AD 連線測試等 Windows 專屬能力） |
  | `netiq_attempt_ledger_invalid` | 409 | NetIQ 最近執行狀態資料不完整或損毀，補跑範圍預覽無法準確計算 |
  | `export_deidentification_failed` | 500 | 排程作業診斷匯出無法確認已完成去識別化（字典來源讀取失敗或結果掃描有殘留），不產生任何檔案 |

  PRTG 目錄與診斷傳輸、校準（含 `capture_busy`）、排程預覽的領域碼同樣登錄在 `ApiErrorCodes`，以程式為準。用戶端中斷（請求已取消）回 499＋`request_cancelled`、不記錯誤日誌。`message` 一律是**可直接顯示給使用者的繁體中文**——
  前端不做錯誤碼→文案對照表（維護不動的東西就不要建）。
- **例外處理單點化**：例外→(狀態, 錯誤碼, 訊息) 的對應表只有 `ApiExceptionMapping` 一份；MVC 內由 `ApiExceptionFilter` 套用，
  MVC 以外（中介層、驗證、路由階段）由 `ApiExceptionHandler`（`IExceptionHandler`）套用，只接 `/api` 請求，頁面請求轉 `/error`。
  `/api` 下沒有本文的 403／404／405／413／415 由 `ApiStatusEnvelope` 補成信封。對應表把未捕捉例外轉成 `server_error` 信封（HTTP 500）、
  完整堆疊寫 Web 端 NLog；業務錯誤由 Service 拋 `DomainException(code, message)`，
  Filter 轉 4xx 信封。Controller/Service 不寫 try-catch 樣板；領域例外自帶狀態碼與錯誤碼者（`PrtgTransferStoreException`）由 Filter 依例外轉譯；去識別化失敗另有專屬例外 `RunExportDeidentificationException`，訊息與屬性只含來源名稱與殘留類別次數、不含原值。
  **樂觀鎖衝突另有一支**：處理狀態三表以
  `UpdatedAt` 當並發權杖，store 把 `DbUpdateConcurrencyException` 轉成 Core 的
  `ConcurrentUpdateException`（訊息帶「哪一筆被搶先改了」），Filter 對應 409＋`conflict`——
  多人同時操作是正常情境不是故障；風險日詳情的處理面板收到 409 後自動重載當日資料。
- **例外訊息不外洩**：只有領域例外（`DomainException`，以及 `ApiExceptionFilter` 已登錄的專屬型別：
  `ConcurrentUpdateException`、`PrtgScopePurgeBusyException`、`PrtgTransferStoreException`、`PrtgScopeConflictException`、
  `RunExportDeidentificationException`、`NetiqDiscoveryException`）的訊息可以給使用者；其他例外（IO、網路、JSON、SQL、HttpClient 等）的原文可能含檔案路徑、網址或連線字串，
  回應與畫面只給寫好的中文說明，原文只進 NLog。規則只有一處：`UserFacingMessage.For(ex, 備用說明)`（`LogForesight.Web/Models/UserFacingMessage.cs`）——
  領域例外回原訊息，其餘回備用說明；呼叫端自己用 `Log.Warn(ex, …)` 寫原文。`UserFacingMessageGuardTests` 掃 `LogForesight.Web` 中任何成員鏈結尾的 `.Message`（不綁變數名稱），以及 `LogForesight.Core` 把 `.Message` 賦值給屬性或欄位的行：把例外 `.Message`
  放進回應、DTO、`Fail(`、`DomainException(`、會回給畫面的狀態欄位或維護主控台的寫法只能出現在測試內附理由的白名單，白名單項目對不到程式碼也算失敗。
  Core 的 PRTG 狀態欄位走 `PrtgFailureText.ForStatus`（`PrtgClientException` 的訊息可留，其他例外給固定說明與型別名）。
  新增例外型別要交給 Filter 對應時，同時登錄進 `UserFacingMessage`。
  交辦協調器（`WorkOrderCoordinator`、`IssueCaseCoordinator`）給使用者看的規則違反一律擲 `WorkOrderRuleException`，由 `ApiExceptionFilter` 對應 400；其他 `ArgumentException`／`InvalidOperationException` 由 Filter 記錄後回 500 與固定說明。`UserFacingMessage` 登錄的型別在 Filter 都要有對應（`ApiExceptionFilterTests` 守門）。
  給使用者的訊息字面（`DomainException(`、`Fail(`、`throw new …Exception("…")`、`Message =`）不寫類別名前綴，也不直接寫內部代碼（主機分級顯示「核心／一般／測試」、PRTG 取數策略顯示「保守／激進」），
  由同一個測試類別的第二條守門檢查。
- **409 另外兩種語意（執行類端點）**：「被另一個執行互斥擋下」（取數執行中不放行手動 AI、
  回填與結構同步／環境探測互斥）與「沒有可停止的對象」（停止類端點找不到進行中的執行）
  一律回 409，不是 400。分界線是「你送錯了」（400，例如天數不合法、服務未設定）
  與「現在不行，等一下再試」（409）——呼叫端要分得出重試有沒有意義。
  訊息一律回可直接顯示的中文，前端不依狀態碼組字。
- 分頁：請求 `page`（1 起）、`pageSize`（上限 200）；回應 `data: { items, page, pageSize, total }`。
- 日期格式：`yyyy-MM-dd`（date）／ISO 8601（timestamp），前後端一致，不做隱式時區轉換。

## 8. 前端規範

### 8.1 JS 架構（原生 ES Modules）

- `core/api.js`：fetch 包裝的**唯一出口**——組信封解析、錯誤 toast、401 導登入、
  非 GET 自動帶 `X-Requested-By`、掛載前綴（§8.1a）。頁面模組不得直接呼叫 `fetch`
  （含檔案上傳：傳 `FormData` 進來即可，它不會自己設 Content-Type，boundary 交給瀏覽器）。
  下載檔案也走這個出口：`api.download(url)` 沿用有界讀取（預設上限 64 MiB）、GET 逾時與 401 導登入，
  回傳 `{ blob, filename }`（`filename` 取自 Content-Disposition，沒有則為 `null`，由呼叫端給預設），
  失敗一律丟 `ApiError`、不整頁跳轉；取得 blob 後以同檔匯出的 `saveBlobAsFile(blob, filename)` 觸發儲存
  （暫時 `<a download>`，用完即 revoke 並移除）。頁面模組不得直接呼叫 `fetch(` 或 `location.assign(`
  （`FrontendMiscUiTests` 掃全部 `pages/*.js` 守門）。
- `core/paths.js`：站台掛載前綴的唯一出口（§8.1a）——`appUrl()` 補前綴、`appPath()` 去前綴。
  獨立成模組是因為 `ui.js` 也要用它，而 `api.js` 反過來用 `ui.js` 的 toast，放一起會成環。
- `core/ui.js`：toast（Bootstrap Toast）、確認對話框（Bootstrap Modal 包裝，
  破壞性操作一律經過它）、表格渲染 helper（欄位定義 → `<table>`，含空狀態與載入中列）、
  勾選清單 `checkboxList`。後者可選 `filterable`：加一個即時篩選框
  （比對顯示名、不分大小寫）與捲動高度上限，供「負責人」這類數十人的清單使用；
  **篩選以隱藏（`d-none`）實作、不移除節點**——移除的話被篩掉的已勾選項目會連值一起消失
  （呼叫端一律以 `input:checked` 讀值）。目前啟用於問題負責與靜音負責人與主機負責人兩處，
  其餘呼叫端不傳此選項、行為不受此選項影響。
- `core/format.js`：日期、風險等級徽章、狀態徽章的統一格式化（風險/狀態的顯示規則只寫一次）。
- **`core/` 模組總表**（`wwwroot/js/core/` 全部檔案；上列四個模組的細節不重複）：

  | 模組 | 職責 |
  |---|---|
  | `alert-tools-table.js` | 告警工具決策表（靜音／抑制／統一標記／不再打擾），規則頁與設定頁共用（§9.7） |
  | `api.js` | API 呼叫唯一出口，含 `api.download`、`saveBlobAsFile`、`getCurrentUser`、`hasCapability` |
  | `async-guards.js` | `createSeqGuard`（查詢序號守門）、`pollWhile`（狀態輪詢），見 §8.6 |
  | `badges.js` | 側欄徽章全站唯一計時器：每 60 秒刷新，分頁隱藏不打 API、回前景立即刷新（§9.4a） |
  | `brand-align.js` | 品牌副標題字距對齊（§9.9b） |
  | `charts.js` | Chart.js 包裝層（§8.3） |
  | `date-range.js` | 期間快捷鈕的計算與綁定（§8.6-8） |
  | `format.js` | 風險／狀態／日期等顯示格式化；類別與嚴重度名稱取自 `window.LF_LABELS` |
  | `handling-statuses.js` | 處理狀態目錄（名稱、顏色、是否結案、說明欄規則）與預計完成日上限 `MAX_DUE_DATE_DAYS`（90） |
  | `layout.js` | 側欄選單、目前使用者、登出、執行中告示、字級 |
  | `markdown-lite.js` | AI 文字唯一出口（安全子集，絕不 innerHTML；LaTeX 換成一般文字，§9.9c；伺服器端同一套規則在 §8.6b）；只放得下純文字的地方用 `aiPlainText()` |
  | `note-editor.js` | 說明輸入的字數計數與本機草稿（鍵 `lf-draft:{userId}:{draftKey}`，登出時清除） |
  | `paths.js` | 站台掛載前綴：`appUrl()`／`appPath()`（§8.1a） |
  | `prtg-acceptance.js` | PRTG 維護頁「最近一次排程驗收」三項判定（純函式） |
  | `prtg-diagnostic-upload.js` | PRTG 診斷檔分片（4 MiB）上傳、續傳與雜湊 |
  | `prtg-probe-types.js` | 從環境探測輸出擷取實際觀察到的 sensor 類型 |
  | `prtg-scope-labels.js` | PRTG 啟用狀態與數值取數對象的顯示字串，維護頁與排程作業頁共用 |
  | `prtg-sensor-categories.js` | PRTG sensor 分類（流量／磁碟／CPU／記憶體／連通性／硬體健康）的中文顯示字典（label 與表格短稱） |
  | `report-view.js` | 報告全文共用呈現（風險／體檢／權限異動三種） |
  | `run-phases.js` | 取數進度軌的 phase 文案與單位（§9.10） |
  | `safe-return-url.js` | 登入後導回網址的站內相對路徑檢查（純函式） |
  | `sha256-stream.js`、`sha256-worker.js` | 增量 SHA-256 與其 Web Worker（診斷檔雜湊，不把大檔留在頁面記憶體） |
  | `storage.js` | `safeStorage`：localStorage 的安全包裝，見 §8.6 |
  | `ui.js` | toast、確認對話框、表格、分頁、載入／空／失敗狀態等共用元件 |

- `pages/*.js`：一頁一模組，`_Layout.cshtml` 只載入 `core/layout.js`，各 View 自己以 `<script type="module">` 載入對應頁模組；
  頁面需要的初始參數（如 record id）用 `data-*` 屬性放在 View 的根元素上，JS 讀取——
  **cshtml 內不寫 inline script、不用 Razor 內插 JS 變數**。
  例外只有下列四段 inline script，皆帶每請求 nonce（`nonce="@Context.GetCspNonce()"`，§6.5）；新增 inline script 必帶 nonce，
  `CspPolicyGuardTests` 掃所有 View 守門：`_Layout.cshtml` 與 `Login.cshtml` 各一行
  `window.LF_BASE = Request.PathBase`（§8.1a，必須早於任何 module）；`_Layout.cshtml` 的
  `window.LF_LABELS`（問題類別名稱表 `categories` 與嚴重度中文名 `severities`，server-render 為單一顯示字典，
  `format.js` 的 `CATEGORY_NAMES`／`SEVERITY_NAMES` 由它取值，登入頁不需要所以不帶）；`Login.cshtml`
  尾端一段 `load` 事件備援（`login.js` 未載入成功、`LF_LOGIN_READY` 不為 `true` 時顯示資源載入失敗並停用送出）。
- 禁止引入前端框架/打包工具（React/Vue/webpack…）——本專案的前端複雜度用「模組化原生 JS」
  就能維護，工具鏈越少、五年後越可能還編得起來（對應決策 #4 的防廢棄考量）。
  第三方 JS 套件僅限白名單：Bootstrap（範本內建）＋ Chart.js（§8.3）；新增套件需符合
  §8.3 的選型限制（開放授權以 MIT 優先、排除中國起源/中國社群主導維護的套件）並更新本文件。
- **圖示資產白名單**：Bootstrap Icons（MIT）——**僅手動複製 28 個 symbol**
  到 `wwwroot/img/icons.svg` 單一 sprite，屬純靜態 SVG 資產、**無任何執行程式碼**、零外部請求、
  不引入字型檔，故不受上面「前端套件」的執行風險限制；用法見 §8.2「圖示」。
- **字型資產白名單**（見 [DESIGN-SYSTEM.md](DESIGN-SYSTEM.md) §3）：Fira Sans／Fira Code
  （SIL OFL，Mozilla 出品）——**self-host 的 latin subset woff2**（`wwwroot/fonts/`，共 5 檔約
  134KB），屬純靜態字型資產、零外部請求、**不透過 CDN／Google Fonts**（違反上面的無外部請求原則）。
  拉丁字由 `@font-face` + `unicode-range` 接管，**中文一律走系統字 fallback**（微軟正黑）——
  不引入 MB 級中文 webfont，維持零依賴精神。

### 8.1a 站台掛載路徑（可掛在 IIS 子 Application）

站台可能掛在網站根目錄，也可能是 IIS 的 Application（`http://host/LogForesight/...`）。
IIS in-process 託管時 ASP.NET Core 會自動填 `Request.PathBase`；Kestrel 直曝而前面的
反向代理加了前綴時，用 `Server:PathBase` 設定鍵（預設空）補上。

`_Layout.cshtml` 與 `Login.cshtml`（不套主版面，**兩處都要**）server-render
`window.LF_BASE = Request.PathBase`，前端據此補前綴。

**紅線：前端不得寫死 `/` 開頭的路徑。**

| 情境 | 用什麼 |
|---|---|
| API 呼叫 | `api.js`（出口已補前綴，`/api/...` 字串照寫） |
| 連結組裝、轉址 | `core/paths.js` 的 `appUrl()` |
| 路由比對（選單高亮、頁面判斷） | `appPath()`——直接比 `location.pathname` 會**靜默失效**，不是 404 |
| cshtml 資源／連結 | `~/`（tag helper 會展開）或 `@Url.Content("~/...")` |
| CSS 內的資源 | 相對路徑（`../fonts/...`） |

`appUrl()` **只在值即將寫進 `href`／`location` 的那一處套一次**——重複套用會變成
`/LogForesight/LogForesight/...`。判準是「**誰負責寫入，誰套**」：頁面模組自己建連結、
自己指派 `href` 時自己套；把值**交給** `core/ui.js`（sprite、整列可點、`rowHref`、kpiStrip）、
`core/charts.js`（下鑽 `url`）、`core/layout.js`（選單表）這些 helper 時維持 app 相對，
由 helper 在寫入的那一刻套，頁面端不得先套。

`toast()` 的 `options.link`（`{ href, text }` 或其陣列）不屬於上述 helper：`ui.js` 只把 `href` 原樣指派給 `<a>`，
**不套 `appUrl()`**，由呼叫端傳入前自己套一次（例：`records.js` 交辦建單成功的 toast 傳 `appUrl('/work-orders/' + id)`）。
toast 的 message 若是 `Node`（例：自建的 `<a>`），連結同樣由組裝者自己套。

### 8.2 設計系統（Bootstrap 為基底、功能取向的自訂外觀）

Bootstrap 提供柵格、表單元件與可及性行為；**頁面外觀不受限於 Bootstrap 預設風格**。
設計目標只有一個：**維運人員打開頁面 3 秒內看到最該看的東西**，美化是為這個目標服務。

**設計 token（`base.css` 的 `:root` 自訂變數，全站樣式的唯一取值來源）**：
樣式表分四層、依序載入 `base.css` → `components.css` → `layout.css` → `pages.css`，唯一引用點是 `Views/Shared/_Styles.cshtml`；
文字角色、揭露、按鈕與寬度規則見 DESIGN-SYSTEM §8。
具體取值與 v1→v2 對照一律查 **docs/DESIGN-SYSTEM.md**，本節只記原則。
頁面與頁模組不寫 inline style；動態量值以 CSS 變數交給 class。

```css
:root {
  --lf-primary: #1e40af;          /* v2 主色＝企業藍（blue-800），見下方 retheme 說明 */
  --lf-accent: #d97706;           /* v2 琥珀強調（KPI 亮點／需注意），剋制使用 */
  --lf-sidebar-bg: #0f1d3a;       /* 深海軍藍側欄（與主色同族） */
  --lf-content-bg: #f8fafc;       /* 淺灰內容區（slate-50） */
  --lf-card-bg: #ffffff;          /* 白卡片 */
  --lf-font-family: "Fira Sans", …;   /* 拉丁自架 Fira，中文系統字 fallback */
  --lf-font-mono: "Fira Code", …;     /* 技術值等寬字（事件ID/主機名/路徑） */
  /* 字級（--lf-font-size-xs~2xl/stat）、間距（--lf-space-1~6）、圓角
     （--lf-radius-sm/base/lg/pill，v2 收緊一階）、陰影（--lf-shadow-xs~lg）、focus ring 皆成 token */
  --lf-risk-high: #dc2626;  --lf-risk-mid: #d97706;  --lf-risk-low: #64748b;
  /* 每個語意色另備 -soft companion（如 --lf-risk-mid-soft）供淡色徽章使用 */
  /* 圖表分類色盤（8 類風險類型固定對應，見 §8.3） */
}
```

元件樣式只引用 token、不散落 magic value——調整外觀改一處全站生效，這是「不用標準
Bootstrap 風格」與「維護成本最小化」能同時成立的前提。

**視覺風格**：Data-Dense Dashboard × Swiss 極簡，主色企業藍 `#1e40af` + 琥珀強調，自架 Fira
字型；完整風格定位、色盤與 token 對照見 [DESIGN-SYSTEM.md](DESIGN-SYSTEM.md)。

**Bootstrap 元件級變數 retheme**：透過 Bootstrap 5.3 的**元件級 CSS 變數**（如 `.btn-primary` 的
`--bs-btn-bg`、`.pagination` 的 `--bs-pagination-active-bg`、`--bs-link-color` 等）把按鈕/表單/
分頁/頁籤統一 retheme 成主色——**只覆寫 CSS 變數、不改 Bootstrap 原始碼**，升級 Bootstrap
仍零成本，且全站外觀一致。`.nav-tabs` 一併改為**底線式頁籤**（無外框），三個用 `nav-tabs`
的頁面零 markup 變更即生效。vendored Bootstrap 為 5.3.8（元件級變數需 5.3 以上才生效），
純靜態檔置換、無 build step。

**共用篩選工具列與 chip**：問題查詢／規則維護／主機／
使用者頁的搜尋＋快速篩選共用一組元件——
`.lf-toolbar`（一列式篩選列：欄位列＋分節列；組與組之間只用間距分開，不畫直分隔線；標籤限一行、最寬約 20 個字，全名在提示裡）與
`.lf-chip`（藥丸狀篩選鈕，淡底／主色 active，取代裸 `btn-group`，比按鈕輕、比純文字可點）。
`ui.js` 的 `renderChips(container, { items, attr, activeValues, multi, onToggle })` 是唯一
渲染工廠（`multi=false` 單選＝點擊清掉群組內其他 active，適合狀態/排序方向；`multi=true` 多選
＝空集合代表不限）。各頁篩選一致性靠共用元件保證、不靠各頁自律——這是各頁改版
（規則/主機/使用者的快速篩選、問題查詢的群組 chip、風險日詳情的狀態面板）的共同基座。

**圖示**：採自架單一 SVG sprite（`wwwroot/img/icons.svg`，Bootstrap Icons MIT 子集，見 §8.1
白名單），零外部請求、無字型下載。cshtml 內以 `<svg class="lf-icon"><use href="@Url.Content("~/img/icons.svg")#名稱"></use></svg>`
引用——Razor **不會**解析 SVG `<use>` 內的 `~/`，得用 `@Url.Content` 顯式求值；
寫死 `/img/...` 在子 Application 下會 404（見 §8.1a）。JS 動態產生的內容用
`ui.js` 的 `icon(name)`（`createElementNS` 建 SVG）。圖示一律 `aria-hidden`、跟隨文字色與字級，
**裝飾性、不得比風險訊號搶眼**（原則 1）——側欄與按鈕圖示皆降透明度處理。

**視覺層級三原則（所有頁面的排版依據）**：

1. **嚴重度驅動顯著性**：畫面上最醒目的元素必須是當前最嚴重的問題——「重大」/高風險卡片
   加粗左紅邊、排序置頂、數字放大；裝飾性元素（icon、插圖、漸層）不得比訊號更搶眼。
   介面本身維持低飽和（灰藍白），紅/黃只保留給風險訊號，異常自然從畫面裡跳出來。
2. **數字優先**：統計卡採「大字數字（2rem+）＋小字標籤＋趨勢箭頭」結構，掃視即得；
   文字說明放次要層級。
3. **語意色全站一致**（`format.js`／`base.css` 單點定義）：
   風險「高」`danger`、「中」`warning`、「低」`secondary`；嚴重度 High `warning`、
   Medium `info`、Low `neutral`；「重大」旗標徽章 `danger`；處理狀態 open `danger`、
   in_progress `primary`、resolved `success`（對外三態，見下）；執行結果 成功 `success`、
   有警告 `warning`、失敗/中斷 `danger`、未執行 `secondary`。同一個顏色在圖表、徽章、卡片、
   時間軸中意義相同。

   **嚴重度顯示名**：High=高、Medium=中、
   Low=低，單點定義於 `format.js` 的 `SEVERITY_NAMES`/`severityName()`。原第四級 `Critical`
   已收斂進 High，其「命中即列為高風險日」的職責改由規則旗標 `ElevatesDayRisk` 承載，
   畫面上以獨立的「**重大**」徽章（`format.js` 的 `elevatesBadge()`）呈現於嚴重度徽章旁——
   詳情頁重點問題列與規則維護頁共用同一顆徽章。
   內部值（Set、URL 參數、API 欄位、`<option value>`）一律維持英文，只有畫面文字轉中文。
   與日風險等級的「高風險/中風險/低風險」
   （`riskBadge`）的區隔：日風險徽章一律帶「風險」後綴、色系不同（見上），嚴重度徽章不帶後綴。

**版面骨架**：深色側欄（依能力**分組**顯示選單項——監控作業／系統管理／系統，空群組連
標題一起省略）＋淺灰內容區＋白卡片網格；上方 topbar 顯示頁面標題。**徽章一律「顏色＋
文字」**，不做只靠顏色區分的 UI（色弱可用性；圖表的對策見 §8.3）。徽章統一走**淡色系統**
（`.lf-badge--success/danger/warning/info/primary/neutral/dark`，soft 底＋同色深字＋hairline
邊，`format.js` 的 `statusBadge()` 為唯一工廠）——**唯一例外是風險「高」維持實心紅**，確保
風險是畫面最響亮的元素（原則 1）。共用 helper 集中在 `ui.js`：`button()`（統一按鈕）、
`bindTabs()`（頁籤切換）、`renderPagination()`（分頁）、`icon()`（SVG 圖示）。報告全文維持
`<pre class="report-text">` 等寬原樣呈現（含框線符號），但外層卡片給足留白與工具列
（複製、下載 txt），不是把 txt 直接貼在白背景上。說明文字依 §8.6a 取捨，收進 `?` 的走
`question-circle` popover（`layout.js` 的 `initHelpPopovers()` 統一初始化），大型表單的
次要欄位以 Bootstrap collapse 漸進揭露（如規則頁的處置知識庫預設收合）。

**頁首元件 `renderPageHeader`**（`ui.js`，樣式 `.lf-page-header`）：topbar 是每頁唯一的標題（唯一的 `<h1>`，
頁面檔案不得再出現 `<h1`）；頁內頁首只放「一句話副標」與該頁的頁面層級動作，每頁至多一個 `btn-primary`
（DESIGN-SYSTEM §6b）。用法 `renderPageHeader(container, { subtitle, actions, help })`：`subtitle` 為字串或
Node 陣列（動態主體名稱以 `strong` 放在開頭，一律走 `textContent`／DOM），`actions` 為按鈕 Node 陣列
（保留原 id 與事件綁定，查找按鈕的程式要排在渲染頁首之後），`help` 為 `{ content, title }` popover。
`< md` 時動作換到副標下方。頁面頂部已是篩選工具列、或動作鈕屬於頁籤／卡片內的頁不放頁首；
套用清單由 `PageHeaderUiTests` 守門。

### 8.3 圖表規範（Chart.js）

**選型**：

| 候選 | 授權 | 評估 |
|---|---|---|
| **Chart.js v4 ✅ 採用** | MIT | 輕量（單檔 ~200KB、免打包工具，契合 §8.1 無 build 工具鏈的決策）；折線/長條/環圈完全覆蓋本專案圖型需求；`onClick` 事件回傳資料點索引，下鑽（§8.4）天然支援；社群量大、文件完整，主要維護者為國際社群 |
| Plotly.js | MIT | 功能最強但單檔 3.5MB+，主打科學繪圖；本專案圖型簡單，重量不成比例。列為未來需要進階圖型（熱力圖等）時的備選 |
| ApexCharts | MIT | SVG 渲染、預設外觀佳，可接受的替代品；生態與文件量不及 Chart.js，不採 |
| Apache ECharts、AntV/G2 | Apache-2.0 / MIT | **排除**——中國起源且由中國社群主導維護（依 §8.1 選型限制） |
| D3 / uPlot | ISC / MIT | D3 太底層（開發成本高）；uPlot 太精簡（無互動配套），皆不採 |

**使用規則**：

1. 自架於 `wwwroot/lib/chartjs/`（內網環境不用 CDN），鎖定版本、升版走 PR。
2. 頁面模組**不直接呼叫 Chart.js**——一律經 `core/charts.js` 包裝層：
   `charts.line(el, spec)`、`charts.bar(...)`。包裝層統一注入
   設計 token 色盤、字型、tooltip 樣式與點擊下鑽接線。換圖表庫＝只改這一個模組
   （SOLID 的 O；也是防廢棄的保險）。
3. 色彩：風險/嚴重度圖用 §8.2 語意色；8 種風險類型用固定分類色盤（token 定義），
   同一類別在所有圖表中同色。
4. 可及性配套：折線/長條圖卡右上角提供「表格」切換鈕，以資料表格呈現同一份數據
   （色弱/精確讀值/複製需求一次滿足——資料本來就在前端，零後端成本）。占比類的資訊不用圓餅圖：
   以橫向堆疊條加常駐的數字呈現（報表總覽「還沒結案」卡的處理進度、處理成效的帳齡卡），不需要表格切換。沒有 PNG 下載：需要圖檔時走
   「列印 / 存成 PDF」。
   表格沿用切換當下圖表的高度、在裡面自己捲動，卡片與旁邊的卡不變形；列印時解除高度。
   圖表動畫的長短讀 `--lf-motion-mid`，減少動態時不播（`core/charts.js`）。
   **重繪不得殘留**：`attachToolbar` 對同一容器重複呼叫時，先清除自己上次
   產生的按鈕與隱藏表格再建新的——不清的話每點一次期間快捷就多一顆「表格」鈕與一份表格。

### 8.4 下鑽（drill-down）規則——「報表關連到實際項目」的統一機制

**統計數字不是終點，是入口**。全站任何聚合呈現（圖表資料點、統計卡、排行列）都必須
可點擊，導向帶對應篩選條件的明細頁：

| 來源 | 點擊後導向 |
|---|---|
| 類型分布圖的某一段（如「儲存裝置×高」） | `/records?categories=Storage&severity=High&from=...&to=...` |
| 趨勢折線的某一個資料點（某日高風險數） | `/records?riskLevels=高&from=該日&to=該日` |
| 儀表板統計卡（未處理問題，逾期數在標題） | `/records?view=issue&statuses=open&riskLevels=高,中,低&from=...&to=...`（`overdue=true` 只在明細視角生效，見記錄查詢的篩選支援矩陣） |
| 主機清單的一列（儀表板、報表） | `/hosts/{id}`（時間軸） |
| 執行監控異常彙總的一列 | 該錯誤的執行詳情清單 |

實作依託 §8.6-2 的既有決策（清單頁篩選與 URL 查詢字串同步）——下鑽只是「組出正確的
查詢字串再導頁」，明細頁不需要為下鑽寫任何額外程式碼。`core/charts.js` 的 spec 帶
`drillTo(dataPoint) => url` 回呼，接線集中在包裝層。**驗收標準：主管在報表頁看到任何
一個數字，最多兩次點擊就能看到組成這個數字的實際風險日清單。**

### 8.5 頁面殼與 View 的關係

每個 View 只含：頁首容器、空的容器元素（含 `data-*` 初始參數）；頁面標題由版型 topbar 輸出（每頁唯一的 `<h1>`）。
所有動態內容由頁模組呼叫 API 後渲染。這是決策 #5 的直接推論：**View 沒有資料，就沒有
「同一份資料兩個來源」的維護問題**，頁面行為全部可以從 API 層測試。

### 8.6 使用者便利性規範（決策 #4 的具體化，逐條可驗收）

1. 清單頁的篩選條件**以網址查詢字串為準**，不一律記 `localStorage`：下鑽（§8.4）帶參數進頁是主流程，
   `records`、`audit`、`hosts`、`reports`、`permission-changes` 進頁時讀網址參數還原條件；
   `records`、`reports`、`permission-changes` 另把目前條件以 `history.replaceState` 寫回網址（可複製分享）。
   記在本機的篩選類偏好只有兩項：權限異動檢核頁（網址沒帶任何篩選參數時還原上次條件，鍵 `lf.permissionChanges.filters`）
   與儀表板時間窗天數（`lf.dashboard.days`）；報表的處理狀態範圍刻意不入 `localStorage`（§9.6）
2. **所有清單支援表頭點擊排序**：`renderTable` 的欄位定義帶 `sortKey` 即可點擊，
   同欄再點切換 asc/desc、換欄回到該欄的 `sortDefaultDir`（未指定則 asc），切換邏輯集中在
   `core/ui.js`，呼叫端只需套用收到的 `{key, dir}`。伺服器端分頁頁（`records`／`hosts`／`audit`）
   排序下推 API（`sort`/`dir` 查詢參數）；本地清單頁（`users`／`rules`／`suppressions`／執行監控
   單日明細與異常彙總）用共用的 `sortRows()` 在瀏覽器內排序。與篩選同步 URL 查詢字串
   （篩選結果可以複製網址給同事）——彙總視角切換時排序重設，因為欄位命名空間不同（見 records.js）。
3. 破壞性操作（刪除規則、套用匯入、解除合併）一律二次確認，確認框內**具體描述影響**
   （「將刪除規則 custom-xxx 及其 3 筆抑制設定」，不是「確定嗎？」）
4. 表單錯誤顯示在欄位旁（Bootstrap validation style），API 錯誤 message 直接顯示，不轉譯。
   問題處理狀態的名稱、顏色、是否結案與說明欄規則只在 `core/handling-statuses.js` 定義一次，
   各頁的狀態清單由它衍生（`HandlingStatusCatalogUiTests` 守門值域與後端 `IssueHandlingStatuses` 一致）
5. 空狀態要有指引（主機頁：「尚無主機」加上怎麼建立的說明），不留白畫面
6. 載入中一律有視覺回饋（表格 skeleton 列或 spinner），按鈕送出後 disable 防連點。
   清單換條件（篩選、換期間、排序、換頁、存檔或回覆後重載）不出骨架：舊內容留著但不能按、等久了淡化（DESIGN-SYSTEM §4）。
   例外：報表的處理成效與問題類型重查時收起圖表區、改放骨架（§9.6）。
   **等待動畫只有三種出口，不要再長出第四種寫法**：
   整塊清單載入 → `ui.js renderLoading()`（骨架列）；按鈕忙碌 → `withBusy()`（按鈕內
   spinner＋「⋯中」）；其餘區塊內等待（精靈步驟、輪詢中的狀態文字等）→ `renderSpinner()`
   （spinner＋文字，輪詢更新時只換文字節點、不重建 spinner 避免動畫重置閃爍）。
   聊天泡泡的三點跳動（`.lf-typing`）是對話情境的既有專屬樣式，不在此收斂範圍
6a. **全站執行中告示**：分析與站台跑在同一個行程，執行期間整站回應變慢——告示放在共用版型
   （`core/layout.js` 組裝、`_Layout.cshtml` 留容器），**所有已登入頁面共用同一份**，
   只有一頁看得到原因等於沒有配套。內容：固定「分析進行中」、有分母時帶「第 N／M 單位」、觸發者、
   以及「畫面回應可能較慢，資料仍是完整的」。
   執行中 30 秒、閒置 60 秒輪詢 `GET api/run-activity`；**閒置只降頻不停掉**——停掉的話
   停在同一頁不動的使用者永遠等不到下一次執行的告示。閒置時容器完全空著（零高度不佔位），
   不可關閉、單行、不覆蓋主內容。API 失敗當作沒在跑、同樣不停輪詢。
   該端點**任何登入者可讀**（刻意不掛 `[Permission]`）：變慢的是所有人的畫面。
   狀態另以 `lf:` 前綴的 `CustomEvent` 廣播並保存最後一次於 `window`，頁面模組**訂閱它**
   而不是各自輪詢（比第一次回應更晚才載入的模組讀得到最後狀態，不會停在初值）。
   面板型的一次性查詢（詢問 AI 面板的「AI 回應會變慢」提示）例外：開啟當下查一次、不輪詢。
   觸發者只對具 DevMonitor／Maintain 的使用者回傳，其餘角色的告示不講是誰按的。
   **`isRunning` 是「取數或 AI 任一在跑」的聯集，只能用來決定告示出不出現**；
   要判斷「某個動作現在能不能做」必須看 `isFetchRun`——後端只在取數執行中擋主機更新，
   AI 單獨在跑時那個動作是允許的。
   **頁頂告示只佔一行**（`layout.js` 的 `resolveAlerts`）：健康、執行中、逐日同步、初始設定四種依此順序取最重要的一則；
   還有其他則時，同一列放「另有 N 則提醒」揭露鈕，按下全部列出（再按收回），背景輪詢重繪時維持展開。
   初始設定提示只在儀表板出現；帶 `?from=setup` 進入的目標頁另顯示「返回初始設定精靈」，它固定顯示、不佔那一則的名額（`resolveAlerts` 的 `pinnedKey`）。
6a-1. **不存在的網址**：頁面請求沒有對到任何端點時，`NotFoundPage` 改派到 `/not-found`（版型同沒有權限頁，附「回到總覽」），回應碼維持 404；`/api` 的 404 維持信封、帶副檔名的靜態檔不套頁，未登入者先轉登入頁。
6b. **GET 逾時 60 秒，寫入不逾時**：讀取逾時後把骨架換成失敗狀態並可重試；已知會超過的
   查詢由呼叫端以 `timeoutMs` 覆寫（校準判定、報表匯總、帶處理狀態篩選的記錄查詢）；
   POST／PUT／DELETE **一律不設逾時**——長時間寫入若在客戶端中止，伺服器仍會做完，
   使用者再按一次就是重複執行（重複匯入、重複套用）。逾時文案要指路（縮小查詢範圍）。
6c. **載入失敗狀態附「重試」鈕**：重試只重跑那一段載入流程（整頁重載會丟掉已設好的篩選條件），
   按下後先回到骨架狀態。**找不到資料（404）不給重試鈕**：重試永遠不會成功。
   清單以外跟著條件走的筆數、頁碼、期間說明與暫存的上一次結果（CSV 複製用）在失敗時一起清掉：經 `guardLoad` 的把它們的元素接在清單容器後面，
   自己接住失敗的查詢（問題查詢、執行總表換頁與當日明細）在 `catch` 裡清。同一容器已有較新的載入時，較早那一次失敗不畫也不清。
   報表總覽查詢失敗時結論句、清單與走勢一起收起，停在總覽視角時期間文字一併清掉（三個視角共用那兩段文字）；大螢幕自動更新失敗仍保留畫面。
   404 與資料量超過上限（413）都改顯示後端的白話說明，不寫「請重新整理頁面」——兩者重新整理都不會好；413 保留重試。其他失敗的說明是「請按重試；持續失敗請聯絡系統管理員。」。
6d. **詳情頁整頁查無或無權限**：主機詳情、風險日詳情、使用者詳情與交辦單頁把整頁容器交給 `guardLoad`（`page`），
   404 或 403 時整頁只留一塊說明與返回連結（交辦單頁的 403 另有自己的改派提示），不重試、不另跳提示；原內容收進隱藏容器，晚到的回應不會再出現。
   其他錯誤照常提示、可重試，其他卡片保留。
6e. **取不到目前使用者**：同時呼叫 `getCurrentUser` 共用同一支請求（只提示一次），失敗後下次重送；側欄顯示「選單載入失敗」與「重試」，401 仍導向登入頁。
7. **每頁筆數可選**：`renderPagination` 的每頁筆數下拉固定 10/20/30/50/100，
   預設 20；選擇記在 `localStorage`（per 呼叫端一把 key），下次進頁沿用。問題查詢
   （`records.js`）與交辦單詳情（`work-order-detail.js`，成員表）提供
   「複製為 CSV」按鈕（前端序列化，零後端成本）；其餘表格沒有此按鈕
8. 日期區間提供快捷鈕：昨日／近 7 天／近 30 天／近 90 天（各頁選項略有不同），
   樣式統一為 **`btn-group btn-group-sm` 分段控制**（凹槽＋浮起的選中項，DESIGN-SYSTEM §8.3），不帶文字標籤。
   **期間終點一律錨在昨天**（分析只產到昨天，錨在今天會讓最後一天必然沒有資料），
   「昨日」＝起訖同一天。計算與綁定的單一規則點是 `core/date-range.js`
   （`data-range="{天數}"`）——問題查詢／報表／儀表板／權限異動檢核共用，不各自複製一份
   **起訖日期檢查**同樣只在 `core/date-range.js`（`rangeProblem`）：起日晚於迄日就不送查詢，只填一邊不檢查；天數上限只有報表與 PRTG 使用效果傳入（366 天）。
   問題查詢、稽核、權限異動檢核、交辦總覽「待派」把訊息寫在日期欄旁（`showRangeProblem`），清單區顯示「日期範圍有誤」；帶反日期的網址載入時同一規則。後端對查詢端點仍自動對調
9. **modal 寬度**：表單 modal 欄位 ≥3 組即
   `modal-lg`＋`row g-3` 兩欄排列；檢視型 modal（唯讀展示內容，非表單）一律 `modal-lg`
   起跳。避免「細細一長排」逼使用者在窄欄位裡一路往下捲；<992px（`modal-lg` 斷點以下）
   兩欄自動退回單欄（Bootstrap grid 原生行為，不需額外處理）。內容仍可能超高者另加
   `modal-dialog-scrollable`。短訊息的二次確認框（`confirmAction`）刻意不套用——
   寬版對單句確認文字反而鬆散。
10. **說明文字收斂**：判準見 §8.6a。`helpIcon(content, title)` 是小圖示鈕，`hover`/`focus` 觸發
    `bootstrap.Popover`；放在 `<label>` **之後、`<input>` 之前的同層 sibling**（不巢在 `<label>` 內——
    互動元素巢在 `<label>` 內在不同瀏覽器的點擊/焦點行為不一致，專案內無此前例）。
11. **批次操作跨頁選取**：伺服器端分頁清單若支援批次
    操作，勾選狀態存 `Map<id, rowDto>`（不是純 id 集合）——批次確認畫面通常要顯示「勾了哪些」的
    名稱／摘要，而那些列未必在目前這一頁，只能靠勾選當下存下的物件；翻頁／篩選不清空，僅
    「清除選取」與套用成功後清空。表頭全選只作用於目前這一頁（伺服器端分頁沒有「全部」的概念），
    以 `indeterminate` 呈現「本頁部分已選」。首見於主機頁批次改群組，供之後其他清單頁比照。
12. **使用者名稱欄位固定顯示「顯示名稱(帳號)」**：
    半形括號；前端唯一出口 `format.js formatUserName()`（查無顯示名稱退回帳號），後端組字串的
    敘述句（TriggerText 之類「誰做的」）走 `IUserDisplayNameService.OfAccount()`。DTO 只補
    displayName／account 素材、不在後端組顯示字串（格式是前端的事）；查無對應使用者
    （登入失敗打錯帳號、serverAdmin 本地帳號、已刪除帳號）一律優雅退回只顯示帳號。
    **例外**：使用者管理頁維持「帳號／顯示名稱」兩欄（表格語意已清楚，不合併）；右上角目前
    使用者顯示名稱為主、完整格式放 title（空間有限）；NetIQ 維護頁更新者維持帳號
    （`NetiqOptions` 是直接回傳的 Core 儲存模型，不為單一欄位重造零加值 DTO 複本）。

13. **一鍵全部展開／收合**：可展開列（`renderTable` 的 `rowDetail`／`onRowExpand`）的表格，
    若一次要比對多列細節，表格上方給一個全展／全收控制項（`ui.js` 的 `toggleAllTableDetails`，
    作用範圍為當頁，按鈕文字隨狀態切換）。它走各列自己的切換，`onRowExpand` 照樣呼叫；
    **不建議用在展開內容要另外查的表格**——按一下會同時送出整頁的查詢。
14. **固定動作欄只套直接包的那張表**：`stickyLastColumn` 的 sticky 規則以 `.lf-table-wrap--sticky-action > table > …` 子代鏈
    限定到表頭與資料列最後一欄，排除展開列 `tr.lf-row-detail` 與展開格內的巢狀表格，並以 `:where()` 把特異度壓在 (0,2,1)，
    讓 `.lf-row--highlight` 等列狀態仍蓋得過 sticky 欄白底；展開格 `.lf-row-detail > td` 拿掉 Bootstrap 列 hover 的 inset 陰影，
    hover 巢狀列時只有該巢狀列變色（`TableConsistencyUiTests` 守門）。表格可視寬度不到 16rem 時不固定（DESIGN-SYSTEM §8.4a）。

- **載入失敗的收斂**：骨架列（`renderLoading`）是
  「等一下就會有東西」的承諾；各頁的 `load()`／`init()` 若沒有頂層 catch，中途任何一支 API
  失敗或前端例外，骨架列就**永遠**留在畫面上（錯誤 toast 幾秒後消失，使用者看到的是「一直載入」）。
  `ui.js` 的 `guardLoad(containers, fn)` 包住各頁載入流程，失敗時把骨架列換成「載入失敗」空狀態；
  同一頁的幾個容器只在第一個畫一塊說明，分在不同頁籤（`data-panel`）的容器每個頁籤各畫一塊（群組頁三個頁籤）；
  全部頁面的進入點皆已套用。實際踩到的案例：主機維護頁在**沒有任何 Sentinel 的全新環境**下，
  `fillSentinelOptions` 寫一個不存在節點的 textContent 而丟 TypeError，整頁清單就此卡住
  （根因是 `host-netiq-hint` 節點被漏在 view 之外，已補回並讓提示文字在有無 Sentinel 時都正確切換）。
- **選項載好才能新增**：主機（含「批次登錄 NetIQ 主機」）、使用者、群組、問題負責與靜音四頁的新增按鈕起始停用
  （寫在 View 的 `disabled`；問題負責與靜音的按鈕由程式建立，寫在程式裡），表單要用的選項讀到之後才啟用，沒讀到就維持停用。
  空的勾選清單寫「尚無…」，分不出是沒載好還是真的沒有，存下去就是一筆沒有群組的資料。真的沒有選項時表單照常開。
  使用者與規則維護在清單讀到之前，搜尋與篩選不重畫——重畫會把「載入失敗」與「重試」換成空清單；存檔後重新載入失敗也一樣，不畫存檔前的清單。
  規則頁的「規則」與「告警抑制」兩個頁籤各有說明與「重試」。編輯衝突時按「重新載入」，讀取途中按鈕停用、只讀一次；讀不到時剛填的內容與衝突提示都留著，可以再按一次。
  換成最新內容後算沒有改過，焦點回到視窗（按 Esc 直接關）；讀取途中關掉視窗或改開別筆，晚到的結果不打開視窗、也不蓋掉後來填的內容。
  主機頁在選項沒載好時，搜尋與篩選走完整的頁面載入，不畫出能編輯的清單——用空選項存檔會清掉群組、負責人與 Sentinel。

- **清單查詢與狀態輪詢的唯一寫法**（`core/async-guards.js`，無 DOM 相依）：
  - 會被連按篩選、換頁、切換範圍打斷的查詢一律用 `createSeqGuard()`：發出前 `next()` 取序號，回應或失敗回來先 `isCurrent(seq)`，
    不是最新一次就整份丟掉、不得寫入任何頁面狀態（失敗態只屬於最新一次查詢）。目前用於 `audit`、`dashboard`、`hosts`、
    `permission-changes`、`prtg-admin`、`records`、`reports`、`runs`（執行總表）。
  - 狀態輪詢一律用 `pollWhile(fn, intervalMs)`：`fn` 跑完才排下一輪（在途請求不疊加）、首輪也等一個間隔、
    例外只 `console.warn` 一次並照常續排、`fn` 回傳 `false` 或呼叫 `stop()` 即停。頁面不得 `setInterval(async …)`
    或以 `setInterval` 驅動具名 async 函式（`PollingUiTests` 掃全部 `pages/*.js`）。依狀態切換間隔而以 `setTimeout`
    自排程者（排程作業頁的排程狀態）必須把「排下一輪」放在 `finally`，否則一次例外就讓常駐輪詢靜默停掉。
    `pollWhile` 的背景分頁暫停（`pauseWhenHidden`）與連續失敗退避（`backoffMaxMs`）是選項，常駐輪詢（執行告示、徽章、排程狀態）已啟用，其他輪詢未設時維持固定間隔。`pollWhile` 回呼發出的請求一律帶 `background: true`（`BackgroundPollingHeaderGuardTests` 逐一檢查每個呼叫點）；同一個函式也被按鈕呼叫時以參數區分，按鈕那條不帶。
  - `core/storage.js` 的 `safeStorage`（`get`／`set`／`remove`，全部 try/catch；隱私模式或停用站台資料時 `get` 回 `null`、
    寫入靜默略過）是讀寫 localStorage 的預設入口。`FrontendGuardUiTests.Storage直接呼叫必須改用安全包裝或包在try內` 掃
    `core/`（除 `storage.js`）與 `pages/`：`localStorage.`／`sessionStorage.` 的直接呼叫，該行與前 8 行內必須有 `try {`，
    否則改用 `safeStorage`／`safeSession`；`載入階段會執行的檔案不直接碰Storage` 另鎖 `layout.js`、`report-view.js` 只走 `safeStorage`；
    同檔 `Toast第二參數只能是Bootstrap有的型別` 限 toast 型別為
    `primary`／`secondary`／`success`／`danger`／`warning`／`info`（寫成 `error` 會得到不存在的 `text-bg-error`）。

### 8.6a 說明文字顯示原則與全站用詞規範

**總則**：版面與標籤能說明的就不再寫一遍；真正要講的放 `?`；只有後果性的句子常駐。
畫面上的每一句說明依序問三個問題：

1. **保留常駐**：不可逆操作（「建立後不可修改」）、資料可見性後果（「未分組時一般使用者看不到，負責人除外」）、
   會擋住送出的硬性限制、特殊值語意（「留空＝」「0＝」）、空狀態的「下一步」、含資料的動態狀態句、
   影響當下決策的警示與口徑提醒（「各數字的分母不同，不能互相換算」）。這些不能藏在要滑鼠移過去才看得到的地方，手機上也要看得到。
2. **收進 `?`**（`helpIcon`／`headerWithHelp`／`renderPageHeader({ help })`）：驗證限制的完整說明、
   營運調校指引、格式範例、資料來源、口徑定義。
3. **刪除**：複述欄位名或標題、複述版面已呈現的事（「點選卡片檢視…」「點列檢視…」）、
   與旁邊 `?` 或另一段重複的句子、同頁重複出現的同句提示。

設定頁依此收斂：常駐只留後果句與硬性限制，其餘進 `?`；AI 金鑰與 SMTP 密碼欄已設定時 placeholder 為「留空＝沿用既有」、狀態句只寫「已設定金鑰」／「已設定密碼」，尚未設定時狀態句隱藏（SMTP 密碼欄 placeholder 標「選填」）；「啟用郵件通知」的說明列出實際受它控制的五類通知（執行摘要、高風險即時、每日／每週摘要、交辦單通知、問題上報）。

內容含 `<code>` 排版等 popover 保不住 HTML 格式的情況（如主機頁批次登錄的格式說明）維持常駐，屬技術限制下的例外。
頁首（`renderPageHeader`）至少要有副標、動作或 `help` 其中之一，都沒有就不放頁首。

**三層訊息**：同一件事分三層放，每一層只放該放的東西。

| 層 | 放什麼 | 例子 |
|---|---|---|
| 一眼看 | 結果一個詞；有問題才寫是哪一步 | 「完成」、「● PRTG 部分失敗」 |
| 想知道再看 | 欄名旁的 `?`（滑過、點選或鍵盤移到都會出現）；點一列看每一步。手機寬度沒有欄名，直接點那一列 | 「AI 摘要：不需要（當天低風險，不送 AI）」 |
| 完整定義 | 展開區的連結，直接跳到說明書那一節 | 「這些狀態與步驟是什麼？」 |

- 需要人處理的原因不能只放在滑鼠提示裡：手機沒有滑鼠提示，原因直接寫在狀態下面一行。
- 正常的列不加色點、不加說明：每一列都有顏色，等於沒有重點。
- 同一句話在一頁只出現一次：重複的定義收進 `?`，後果句（例如「儲存後不能修改」）照舊常駐。

**狀態與單位用詞**：每個詞只用在右欄的意思。

| 詞 | 只用在 |
|---|---|
| 停用 | 有人把一台主機、一個帳號、一條規則關掉，或來源移除時系統一起關掉；可以再打開 |
| 統計模式 | 站台沒有接 AI 的運作方式。不用來說某一天的狀態 |
| 未啟用 | 功能開關沒有打開 |
| 未設定 | 缺連線或認證資料 |
| 不需要 | 這一筆本來就不必做 |
| 不適用 | 規則或欄位對這個對象沒有意義 |
| 成功、失敗、部分失敗 | 一次執行的結果。不用「部分完成」「降級」 |
| 部分取得 | 外部系統只給了一部分資料 |
| 已寄出、寄送失敗、部分寄出 | 信件。已寄出＝郵件伺服器已收下 |
| 完成 | 步驟做完了 |
| 正常 | 持續監看的東西目前沒有問題。不用「可用」當狀態 |
| 就緒 | 資料夠用、可以拿來判斷 |
| 待處理 | 要人動手 |
| 待補、待複查、待寄 | 不用人逐筆處理，條件符合時系統會接著做。不承諾一定會自動完成 |
| 逾期 | 交辦過了期限；登入與預覽沿用「已逾期」 |
| 資料較舊 | PRTG 等外部資料太久沒更新 |
| 資料不完整 | 這台這天有資料沒收到或沒讀到。不用「涵蓋」。只算其中一種時要寫清楚，例如「收到但不完整」 |
| 台、主機日、個、張、件 | 主機、一台一天、問題、交辦單、交辦裡的一台主機的一個問題 |
| 筆 | 清單列數。報表與週報的「筆」是一個主機日，同一頁或同一句要寫「一台主機一天算一筆」 |
| 已處理、已結案 | 一天或一張單的狀態「已處理」含不處理、誤報、已知雜訊；問題的狀態「已處理」只有修好；「已結案」是問題的各種結案總稱 |

**全站用詞規範**：文字措辭以**官方用詞（微軟正體中文詞彙）或一般台灣 IT 慣用詞**為主，
以微軟語言入口網（Microsoft Language Portal）詞彙為優先參照，無官方詞才用台灣業界慣用詞：

- 「點選」（一般台灣 IT 慣用；微軟官方「按一下」過於拘謹，與站台語氣不合）；
  「檢視」（微軟官方 view 譯名）；口語句中自然的「看」不強改（例：「看得到這台主機」不動）。
- 同一個動作的按鈕與它開啟的彈窗標題同名。
- 工程用語改白話：使用者看得到的字串不得出現「探活」（寫「連線測試」）、「冪等」（寫重複執行的結果）、「落地」（寫「改到設定值」）、「他名下」（寫「此人的單」）；
  下表與畫面淘汰的名稱（清單與比對方式在 `LocalizationLintTests` 的 `RenamedTerms`）不得出現在畫面、說明書（「這次更新後你會看到的變化」除外）與回給畫面或寫進信件的後端訊息，記錄檔訊息與內建規則內容不受限；
  畫面（Views、`wwwroot/js`）另不得出現英文 `finding`（寫「問題」）、`fallback`（寫「改向」）、`seed`（寫「內建規則」）。`LocalizationLintTests` 守門；
  後端記錄訊息與 AI 提示詞不受英文詞限制。PRTG、NetIQ、API、Endpoint 等專有名詞與進階設定的必要術語照用。
- 陸詞（刷新/保存/設置/服務器/網絡/數據/信息/軟件/硬件/加載/默認/運行/界面/連接/字段/郵件等）
  全面避免；「用戶端」（client 的微軟官方譯名）與「通過驗證」（動詞，非介詞誤用）是正確用法，
  不算陸詞。
- **站台選用名稱**：「權限異動檢核」是該頁的正式名稱（微軟詞彙表無對應詞）；它是一道需要人逐筆核對是否為授權操作的檢核關卡，不是任務清單。
  路由 `/permission-changes` 與 API 路徑不隨顯示名稱改變。
- **交辦與靜音用詞**（畫面、郵件、稽核一致）：
  | 名詞 | 定義 |
  |---|---|
  | 交辦單 | 一個問題 × 一批主機 × 一位處理人；派工、通知、檢視、回覆的單位 |
  | 成員 | 交辦單下的一個（主機, 問題）案件；處理人看到的畫面一律稱「交辦」（如「交辦處理人」「交辦狀態」「交辦逐日同步」），「案件」只留在管理者專屬頁（使用者詳情、PRTG 維護、排程作業、稽核）與進階說明，`HandlerFacingWordingUiTests` 掃前端字串守住 |
  | 進行中／已結案／上報中／暫停／未回覆 | 交辦單的推導狀態；暫停＝問題目前靜音中，未回覆＝處理人從未回覆 |
  | 範圍 | 建單時記錄的主機條件：全站／主機群組／指定主機 |
  | 續掛 | 進行中交辦單自動納入範圍內新出現的同問題主機 |
  | 派工池 | 使用者群組旗標；池成員可被自動派工選中 |
  | 暫停接單 | 使用者旗標；自動派工與看板建議排除此人 |
  | 派工閘門 | 自動派工前的排除條件：已抑制、已知雜訊、嚴重度不列入未處理計算、不再打擾 |
  | 待派 | 期間內出現、通過閘門、未靜音，卻沒有任何進行中案件的（問題, 主機） |
  | 代為結案 | 管理者以自己名義把整張單結案 |
  | 取消交辦 | 收回派錯的單：成員案件關閉，案件寫出的非結案日子回到明確未處理 |
  | 靜音 | 問題層級、有期限的「不吵、不顯示、不進待辦」，到期自動恢復 |
  | 逐日同步 | 背景把案件狀態展開到它涵蓋的逐日列；小量就地完成、大量分批 |
- 檢視範圍涵蓋 Razor views、前端 JS（動態產生的 `textContent`、toast、確認框、空狀態、表頭）、
  後端使用者可見字串（`DomainException` 訊息——API 錯誤直接顯示於前端不轉譯、稽核 summary、
  `RiskReportService` 報告 txt）與 README／部署文件的操作指引段；程式碼註解不列入此規範
  （開發者溝通用語，量大且不影響使用者）。報告 txt 與稽核 summary 的既有歷史資料**不回溯
  改寫**（證據層原則），只在產生端套用統一後的詞彙。

### 8.6b AI 輸出清洗：簡繁轉換與 LaTeX

AI 回覆內容（批次五層分析、Web 互動卡、浮動對話，全部共用同一路徑）在
`AIService.ChatAsync` 單一咽喉點統一清洗（`AiOutputSanitizer.Sanitize`）：先剝除思考／
channel 標記殘留（`<|channel|>`／`<|message|>` 等），再以 NuGet `OpenCC`
（`OpenCC.OpenCC.Converter("cn", "twp")`）做簡體→台灣正體轉換。

**locale 固定用 `twp`，不是 `tw2`**：`tw2` 只做字元級簡繁轉換（如「网络」→「網絡」）；
`twp` 才是片語級台灣慣用詞替換（「网络」→「網路」、「默认」→「預設」、「数据」→「資料」、
「用户」→「使用者」）——本專案要的是台灣用詞而非單純繁體字形轉換，故採 `twp`（相當
OpenCC 標準 `s2twp`）。converter 以 `Lazy<>` 單例持有（建構含字典載入，不逐次建）且已
驗證併發安全，快取（`AiCacheStore`）存清洗後內容。

轉換只作用於敘述文字：回顯欄位（帳號、主機名、事件原文等，`VerbatimKeys`）、行內代碼與三個反引號包住的指令區塊原樣保留。
開頭的三個反引號同一行後面還有反引號時是行內代碼，不當成區塊開頭（和前端相同）。
模型常用三個反引號把整份 JSON 回覆包起來，標成 `json` 或裡面第一個字是 `{`、`[` 的視為回覆本身，不算指令區塊。
OpenCC 的兩個過度轉換會還原（「許可權」→「權限」、「臺」→「台」）。

**簡轉繁逐行判斷**：這一行有簡體字才轉換，否則整行原樣（JSON 回覆是每個字串值各自分行）。整段都轉會把繁體的「項目」「權限」「文件」改成別的詞。
一個漢字符合任一項就算簡體，而且兩項都要求「單獨轉換會變成別的字」（`AiOutputSanitizer.IsSimplified`）：

- Big5（代碼頁 950）沒有這個字，例如「盘」。轉換不會改的字（人名的「堃」「𠮷」）不算。
- Big5 的次常用字區（C940～F9D5），例如「机」「异」。

常用字區的字（台、后、里、准）與符號不拿來判斷。代碼頁直接向 `CodePagesEncodingProvider.Instance` 取，不做全站註冊。
已知限制：整行只有常用字區的字時看不出是簡體（「后台程序」原樣留下）；整行繁體字形的大陸用語不會被換掉；只含「啓」「峯」「爲」「衆」這類異體字的行仍會被轉換。

**LaTeX 在同一個出口換成一般文字**（`LatexSymbols`，規則與 §9.9c 的前端相同），所以伺服器寫出的風險報告與體檢報告不含 `$…$`。
JSON 回覆在**解析之前**先把 `$…$` 裡認得的指令補成兩個反斜線：模型常只寫一個，`$\rightarrow$`、`$\times$` 會被當成合法的跳脫字元而認不出指令，`$\leq$` 則整段解析失敗。
主機排行 CSV 的「最新狀況」讀的是已存下的舊資料，輸出時再轉一次。報告全文不整份轉換（含原始事件訊息，那是證據）。
工作流指紋與郵件去重鍵不含 AI 敘述，不受影響。前後端共用案例與符號對照表：`LogForesight.Tests/JsBehavior/latex-cases.json`。

**快取鍵含系統提示的雜湊**（`WebAiService.GenerateAsync` 一處併入，呼叫端不必各自處理）：提示改了就重新問，不沿用舊回答。
查詢歸納與「產生判讀」的鍵用包進資料界線之前的內容計算——界線帶每次不同的隨機值，混進鍵就永遠不會命中。

**空結果也是答案的回應型別**（`IAiEmptyResultAllowed`，目前只有儀表板「AI 今日焦點」）：模型回空形狀（`[]`、`{}`）時，`AIService` 照常判為失敗（多數情境的空回覆代表模型沒給出內容），
`WebAiService.GenerateAsync` 對這類型別改視為空結果並寫入快取，同一組輸入不再每次開頁都重打 AI。提示詞明確要求「沒有值得優先處理的事時輸出 `{"items":[]}`」（這是合法回應，不會有警告）。其他型別與真正的格式錯誤維持失敗、不快取。

### 8.7 AI 未設定時的行為（統計模式短路）

`Ai.BaseUrl`（或「系統管理 > 設定」頁的 AI 服務位址）未設定時，`AiSettings.IsConfigured`
為否，排程與立即執行的分析自動判斷後，本機分析、NetIQ 機房分析、週體檢三處皆直接以
**統計模式**執行（規則／趨勢／慢速趨勢／關聯層照常運作，只是不呼叫 AI、不逐日嘗試打逾時
再降級）：

新建的資料庫在建庫時寫入一份 AI 位址為空的初始設定（不蓋 `UpdatedAt`／`Revision`），全新站台因此是「尚未設定」；
既有資料庫不寫，沒存過設定的沿用出廠位址。

- 執行輸出印出「AI 未設定：本次以統計模式執行」里程碑；統計模式下不記「AI 呼叫失敗」
  （避免污染執行明細的失敗計數）。
- 體檢窗口內有訊號但 AI 未設定時，結論為「（AI 未設定，體檢敘事暫缺，設定後下次執行自動
  補跑）」，沿用既有「未完成不寫入歷史、下次補跑」語意，不發任何網路請求。
- **AI 未設定時，下列 UI 元素隱藏**（判斷點為 `GET /api/ai/status`）：儀表板「AI 今日焦點」
  區塊；排程頁「AI 診斷傾印」開關與其警示徽章（隱藏不改值——開關值照常載入/回傳，避免
  隱藏期間存檔把設定意外歸零）；執行明細「AI 呼叫」統計列（`aiAvailable || aiCalls > 0`
  才顯示，歷史上真的呼叫過 AI 的執行紀錄仍如實呈現）；NetIQ 維護頁「詢問 AI 現場查詢」
  勾選（送出仍照常帶當前值）。後端各 AI 相關端點本身已有可用性早退，不需要額外的 UI
  端把關。

## 9. 頁面規格

路由 = MVC 頁面殼路徑；每頁列出：能力要求、內容區塊、主要 API。
（資料語意——主篩選、緊急程度排序、兩層報告等——沿用 DB-SPEC 定案，不重述。）

### 9.0 `/login` 登入
- 匿名可達。帳號＋密碼欄位；**密碼欄在任何 Provider 下皆顯示**（Stub 模式設為選填、後端不驗
  密碼，見 §6.2「Stub 免密碼」），登入成功導向儀表板或原請求頁。
- API：`POST api/auth/login`、`POST api/auth/logout`、`GET api/auth/me`
  （回傳 display_name、能力集合、所屬群組、是否為任一主機的負責人 `ownsAnyHost`——側欄選單與功能鈕的顯示依據）。
- 登入後的落點依能力而定，規則見 §6.2「登入落點」。
- **JS module 失敗的降級行為**：本頁的送出、密碼欄顯示全由 `js/pages/login.js`（ES Module）
  接管，module 鏈任一支載入失敗時整套行為都不會綁上。為此有兩道欄杆：
  表單標 `method="post"`（原生送出也**不會把密碼放進網址列 query**），
  以及頁內一段**不依賴 module 的傳統 script**——`login.js` 尾端設 `window.LF_LOGIN_READY = true`，
  該段在 `load` 後若未見此旗標，就顯示「頁面資源載入失敗…」並停用登入鈕。
  沒有這兩道時的症狀是「按登入頁面重整、密碼欄不出現、無任何訊息、伺服器端零紀錄」。

### 9.1 `/` 總覽儀表板（所有已登入角色；user 只見授權範圍統計）
- 區塊：風險類型統計卡（8 類：主數字＝**問題類型數** `IssueTypeCount`——相異 (Source, EventId)、
  跨主機跨日皆去重；次行為涉及主機數、期間累計主機×日、嚴重度分解）、**重點問題 Top 5**、
  高風險主機排行、頂部 KPI 卡列的「待處理」與「權限與安全」組（未處理／逾期、權限異動待確認；具 `Handle` 者多一張
  **我的交辦單**卡：進行中單數，副行今天要處理件數、逾期件數與未回覆單數，連到自己的 §9.4a，資料同側欄徽章
  `GET api/handlers/me/badge`；具 `Assign` 者另有**待派工問題**卡：`DashboardDto.PendingDispatch`，
  資料同交辦總覽待派頁籤的試跑 `GetGaps`（近 7 天：昨天往前 7 天；最近出現日已被處理人結案的主機不計入），主數字＝「可以派」與「派不出去」兩段的問題數相加
  （`DispatchableIssueCount`＋`UnassignableIssueCount`，與待派頁兩段一致；「不會派」不計）、
  超過試跑上限時顯示「超過上限」，副行寫「可以派 N 個、派不出去 M 個」，兩段都是 0 時寫「近 7 天沒人接的問題」；點卡進待派頁籤 `/work-orders#gaps`（不帶落點段）；
  不具 `Assign` 者該欄為 null、不試跑。整包快取的鍵含 Assign 維度）、未回報主機、
  **依群組風險概況**、Web 登入失敗 24h 卡（具 `ViewAudit` 才顯示）。
- **一個問題只歸一個類別**：同一個 (Source, EventId) 的 `lf_top_issues` 列可能帶不同 category
  （規則調整過、或部分主機日未命中規則而落 `Other`）。`AggregateByCategory` 先以
  `MIN(category)` 把每個問題收斂成單一類別再分卡——與依問題視角（`Aggregate` 的
  `g.Min(x => x.Category)`）同一條規則，否則同一個問題會被兩張卡各算一次、點進去卻只出現在一張。
- **全部走 SQL 端聚合，不載入期間內的紀錄**；與報表共用同一組聚合與同一個排行排序，
  兩頁的主機排行、待辦四計數必然一致。三層可見範圍（可見主機／日風險等級顯示範圍／
  可見嚴重度）由呼叫端等價套用（`RecordRepository.ResolveDayRiskLevels`／`ParseVisibleSeverities`
  是唯一定義處），交集為空時整頁歸零而非變全部。**同一頁的分項加總等於全站總數**：
  合併過的主機（墓碑列）其舊識別下的紀錄折進存活主機，群組風險與排行都算得到它。
- **重點問題 Top 5**：位置在主機排行**之前**
  ——全站主視角是問題事件、第二視角才是主機（§8 視角盤點）。一列一個問題（Source＋EventId，
  與依問題視角同一把分組鍵），點列下鑽 `/records?view=issue&source=&eventId=&from=&to=`。
  資料由 `IssueRankingBuilder.Build`（與報表總覽「最需要注意的問題」清單共用同一份投影，兩頁數字必然一致）在既有的
  `GET api/dashboard/summary` 內一併回傳，不另開請求。
  **刻意不含處理狀態外的細節**：處理狀態摘要仍附在列上（未處理主機數），但逐問題的完整
  處理歷程要進依問題視角才看得到；這張卡回答的是「哪幾個問題現在最該優先看」。
- **依「分數」而非數量或單純嚴重度排序**：依 `IssuePriorityScorer.Score` 算出的分數排序（同分時退回
  嚴重度→主機數→總次數當次要鍵，排序穩定）。純數量排序在 2000 台以上會讓 `DCOM 10016` 這種幾乎每台都有、
  每天都一樣的雜訊恆居第 1（資訊量為零）：
  ```
  score = 100 × severityW × hostRatioFactor × spreadW × noveltyW × openW × tierW
    severityW       高=1.0／中=0.6／低=0.3
    hostRatioFactor 0.5 + 0.5×影響率
    spreadW         基準偏離倍數 d → clamp(0.6+0.2×log2(max(d,1)), 0.6, 1.6)；無基準=1.2
    noveltyW        機房首見 ≤7 天=1.3，≤30 天=1.1，否則 1.0
    openW           0.5 + 0.5×(未處理主機數/主機數)
    tierW           受影響主機最高分級：核心=1.2／一般=1.0／測試=0.7
  ```
  常數為使用者定案的固定值，無設定介面。「分數」欄名附 `?`（六項相乘與排序方向），格子顯示總分（整數），`title` 提示顯示六個
  成分權重（「為什麼是這個分數」）——**不做成列展開**：這張表的列點擊已被 `rowHref` 佔用
  （下鑽依問題視角），與展開列（`rowDetail`）在 `renderTable` 是互斥的兩種列行為
  （見 §8.1／`core/ui.js`），改用 `title` 提示不犧牲既有的點列下鑽動線。
- 欄位：問題（含「新」徽章）／分數／嚴重度（含「重大」旗標）／主機數（含**影響率**與基準徽章）／
  未處理台數／**首見**／**出現密度**（N/M 天）／
  **變化幅度**（與前一等長期間比）／總次數。
  - 影響率＝主機數 ÷ 可見主機總數：「600 台」在 2000 台環境是 30%、在 50 台是全滅，
    絕對值無法跨環境解讀。
  - **基準徽章**：基準＝過去 30 天（查詢期間終點往前推，不受查詢
    期間本身影響）出現日台數的中位數，偏離倍數＝最近出現日台數 ÷ 基準；出現不足 3 天視為
    新問題、不顯示徽章。`IssueBaselineCalculator`（純函式）與依問題視角共用
    同一份計算，兩頁數字必然一致。畫面上是主機數格的倍數徽章（`issueBaselineBadge`），「基準 N 台/日 → M 台」
    放在 `title`；問題查詢展開列用單行文字（`issueBaselineText`），問題 CSV 的「vs 基準」欄措辭相同（`ReportCsv.BaselineText`）。
  - **首見**：這個問題第一次在機房出現的日期（↔ `lf_issue_first_seen`，不受查詢期間截斷，
    以 insert-if-absent 落地）；本期第一次出現的日子不同時放在 `title`。第二行回答「還在不在發生」
    （「昨日仍在發生」／「最近 N 天前」）。欄數以 1280 寬不必橫捲為準。
  - 資料來源走 `IIssueAggregateQuery`（`lf_top_issues` 的 GROUP BY），不把整段期間的
    紀錄撈回記憶體聚合；與報表總覽「最需要注意的問題」清單共用 `IssueRankingBuilder`，兩頁數字必然一致。
  - `IIssueAggregateQuery` 的來源鍵就緒是獨立閘門：`lf_top_issues.source_key` 背景每批 500
    列回填，並且 `lf_issue_first_seen` 舊鍵重整標記完成後才可切換新鍵路徑。這條閘門只管
    問題聚合；`lf_risky_events` 的回填雖在其後開始，沒有與本查詢合併的讀取閘門。
    正規化使用 `WorkOrderIssueKey.SourceKeyOf`，`IssueSignatureKey.For` 維持原行為。
  - 主機數以**存活主機 id** 計——合併過的主機不再被算成兩台。
  - **全部主機都已有結論的問題退出清單**（背景見 docs/archive/SCALE-ISSUE-FIRST-PLAN.md §10.6）：不佔用重點清單版面，但卡底誠實顯示
    「另有 N 個問題已有結論（未列入）」——悄悄少幾筆會被誤讀成「問題變少了」。
    一台主機在同一個問題底下的每一筆（記錄檔、規則或 sensor 各算一筆）都已有結論，這台才算已有結論；任一筆未處理或處理中就還不算。
    **目前靜音中的問題**（§9.4b）同樣不列，同一行接「、M 個靜音中」（只有靜音時寫「另有 M 個問題靜音中（未列入）」）；
    數字為 `DashboardDto.MutedIssueCount`，只數「目前靜音中、期間內可見主機上有出現」的相異問題。
    報表總覽「最需要注意的問題」清單套同一條規則、同一句文案，兩頁的排除數字一致（`IssueRankingBuilder.
    ExcludeConcluded`）。此為固定行為，無切換選擇器（刻意，見 docs/BACKLOG.md 的
    「顯示範圍選擇器」條目）。
- 所有統計卡與排行列皆可下鑽（§8.4）；排版遵循 §8.2 視覺層級——有「重大」問題時該類別卡
  加紅邊（`DashboardCategoryDto.ElevatesCount`），全綠時首屏顯示「已分析資料未顯示風險訊號」大字狀態
  （沒事也要一眼確認是真的沒事）。
- **頂部 KPI 卡列分三組**（`kpiStrip`，docs/DESIGN-SYSTEM.md §6b）：風險概況（高／中風險日、監控主機數、收到但不完整（主機日）——有收到但內容不完整或 Security log 未讀取，整天沒收到的不算）、
  待處理（未處理問題、待派工問題、我的交辦單、未回報主機）、權限與安全（權限異動待確認、24 小時登入失敗）；各卡出現條件不變，整組沒有卡時不顯示。
- **「24 小時登入失敗」卡下鑽**（`dashboard.js` 的 `loginFailuresUrl`）：連到 `/audit?actions=login_failed&from=昨天&to=今天`（本地日期），不帶 `result`——
  登入失敗的結果有 `Failed`（密碼錯、AD 驗證失敗、查無帳號）與 `Denied`（帳號已停用）兩種。稽核頁只能依日期篩選、卡片依小時，
  所以清單包含卡片計入的每一筆、另有昨天但超過 24 小時的紀錄，筆數大於等於卡片數字（不屬於下方「同口徑」契約）；卡片副標寫「明細含昨天全日」。
- **預設只顯示第一排**（`core/reveal.js`）：KPI 卡列與風險類型各一顆揭露鈕（風險類型的放在卡片標頭右側，KPI 的放在指標列下方），依實際格線欄數藏起第一排以外的卡，
  按鈕寫出被藏幾項與其中幾項告警（KPI 以建卡時 `variant` 為 `danger` 的標籤集合判定、不看樣式類別，風險類型看重大紅邊）；全部放得下時不顯示按鈕。展開狀態記在瀏覽器
  （`lf.collapse.dashboard-kpi`、`lf.collapse.dashboard-categories`），列印時一律全部顯示。風險類型的順序由後端排定（有高 > 有中 > 問題數）。
  KPI 三組的寬度不量測、也不隨展開改變：CSS 在 `(min-width:576px) and (max-width:1799.98px)` 讓三組 `flex: 1 1 0` 等寬，收合與展開同一組寬度，按下去卡片不換位置。更寬的畫面全部卡片放得下，維持依卡數分寬。揭露鈕靠左，展開後寫「收起其餘 N 項指標」。
- **未回報主機是頂部 KPI 卡列的一張計數卡**：兩千台規模下逐台列出可能數百筆，
  以計數（`SilentHostsCount`）＋下鑽到主機頁的 `/admin/hosts?status=silent`
  篩選（該頁本就有分頁與搜尋，且與此卡同一套「兩天未回報」定義，兩邊數字對得上）。
  0 台時照常顯示 0（secondary 色），不換成空狀態插圖；「沒回報 ≠ 沒問題」放卡片 tooltip，
  PRTG 啟用且其中有 PRTG 感測器異常的主機時副標顯示「其中 N 台有 PRTG 監測項目異常」（`SilentHostsPrtgDownCount`，判定見 docs/PRTG-SPEC.md §9）；此鏡像提示是未回報主機的診斷資訊，不等於正式每日 `silent` finding；正式規則要求完整原生 presence 快照及目前 timeline 證據。此值不能推論整台主機失聯。
- **未回報主機卡依能力分流**：目的地（主機頁的「未回報」篩選）需要 `Maintain`，所以只有持有它的人看到的是連結；其他角色（處理人、主管、開發維運）的卡片不可點，
  tooltip 在「沒回報 ≠ 沒問題」之後多一行「未回報：{主機名}、…」。主機名取自 `DashboardDto.SilentHostNames`：只含檢視者可見範圍內的未回報主機，依名稱排序、最多 5 台
  （`DashboardService.SilentHostNameLimit`），總數大於 5 時尾端寫「等 N 台」，0 台時不帶名單。
- **「需要你處理」列**（`#dashboard-todo`，具 `Assign` 才有；`DashboardDto.AdminTodo`，Manager、Dev 為 null）：頁頂一列連結，只列數字不是 0 的類別，
  順序：最近一趟取數失敗、今天新上報、上報逾期、可派未派（待派卡同一次試跑的可派問題數帶入，不再跑第二次試跑）、
  待派問題太多請縮小期間、派不出去（「派不出去 N 個問題」）、上報沒有收件人、處理人已停用或暫停仍有單、反覆復發、未分組主機；每項連到處理點。可派未派連到 `/work-orders?section=dispatchable#gaps`、派不出去連到 `?section=unassignable#gaps`（落點見 §9.4b「待派落點」），待派問題太多只到 `#gaps`。
  全部為 0 時收成一行「目前沒有需要你處理的項目」。資料與交辦總覽提醒區、管理者摘要信是同一個彙整函式（`AdminReminderService.Compute`，經 `AdminTodoService` 帶快取與可見範圍），
  新類別三處同時出現；「可派未派」依賴使用者可見範圍，不進夜間摘要信。
- **「未處理問題」卡口徑**：副標寫「影響 N 台．風險日未處理 X、處理中 Y」——影響台數與下鑽依問題視角的 `distinctHostCount` 同定義（這些問題影響的全部主機，含其中已有人處理的），
  風險日拆成兩個數字，不相加。重點問題列的名稱一律用後端回的 `issueLabel`（`IssueNames`，見 §9.4b「問題名稱單一出口」），前端不自行組「來源 (事件編號)」。
- **AI 無摘要出口**：沒有 AI 摘要的日子（統計模式或 AI 未跑）全站經同一個出口 `NoAiSummary`：標題顯示當日最重問題的名稱與白話說明
  （重大旗標優先、再嚴重度、再次數，同分依名稱、白話說明決勝；已抑制與靜音中的問題不參與，全部如此才使用；當日無問題寫「今日未偵測到需要處理的問題」，當日資料不完整（`HasCoverageGap`）時寫「資料不完整，尚未偵測到需要處理的問題」），
  空白、舊版佔位括號字與待補暫代文字（`NoAiSummary.QueuedText`），以及不是低風險卻存著「正常／沒有問題」固定句的日子（PRTG 之後才拉高風險），讀取時現場換成最重的問題（`NeedsReplacement`），不搬資料；
  風險日詳情標題區的摘要不重複標題，詳情已清除的日子用資料列原標題。
  顯示用標題不帶降級／放棄後綴（AI 狀態看徽章）；要換標題卻沒有任何可見的問題、又不是低風險時標題留空，資料不完整時照寫資料不完整。詢問 AI 的備料（風險日詳情、儀表板主機列）另寫一行「AI 摘要：待補／已放棄」。
  低風險日的定案標題是「今日狀況正常，無需處理」，資料不完整時寫「資料不完整，尚未偵測到需要處理的問題」（不看有沒有低風險問題），摘要留空。
- **AI 暫時不通**：AI 網路層失敗後互動入口（今日焦點、查詢歸納、判讀、整理說明、規則草擬、詢問 AI）進入 60 秒冷卻，期間不送請求：今日焦點不出現、整理說明等入口顯示一般失敗文字，只有詢問 AI 會寫「AI 暫時無法連線，請稍後再試。」，背景排程不受冷卻影響（細節見 §9.10 AI 窗口）。
- **依群組風險概況**：每個主機群組一列（主機數/高風險日/中風險日/未處理問題），
  點列導向 `/records?groupIds={id}&riskLevels=高,中`。兩千台規模的主要動線是「先看部門、再下鑽個別主機」。
  「未處理問題」欄**只計未處理（Open）**，與 KPI 卡「未處理問題」同一個定義——含處理中會讓
  同一頁的同一個詞指兩件事，且群組加總必然大於卡片。

- **KPI 卡與其下鑽必須同口徑**（契約）：任何 KPI 卡的數字，都必須等於點它進去之後
  那一頁列出的筆數。為此「未處理問題」卡與依問題視角共用兩條規則：
  1. **三層可見範圍全部套用**——KPI 端與查詢頁一樣傳入 `visibleSeverities`
     （`IssueTodoQuery.ResolveActionable` 的參數），被站台隱藏的嚴重度不會只在卡片上冒出來。
  2. **問題去重的鍵一律大小寫不敏感**——SQL 端以 `UPPER(source)` 收斂，記憶體端
     （`IssueTodoQuery.Aggregate`）用大小寫不敏感比較子，否則同一問題的來源名稱大小寫不同時
     卡片會多算。
  下鑽網址帶的 `riskLevels=高,中,低` 在依問題視角等同**不篩**，不是漏篩：這個參數
  **在依問題視角被解讀為問題嚴重度**（不是日風險等級，見
  `RecordListQueryService.MapRiskLevelToSeverities`），而 `IssueSeverity` 值域只有
  Low/Medium/High/Critical 四個、「高」展開為 High＋Critical，三級全帶即涵蓋全部四值。
  **例外（刻意）**：重點問題 Top 5 與報表總覽「最需要注意的問題」清單會排除「全主機已有結論」的問題
  （`IssueRankingBuilder.ExcludeConcluded`）——排行榜的用途是聚焦還沒收尾的問題，
  與 KPI 卡的母體本就不同，這個差異不需要收斂。
- **日風險等級顯示設定的影響**：統計母體經
  `RecordRepository` 已排除被隱藏等級的風險日（見 9.9b 1b）；前端另依
  `GET api/settings/display` 把被隱藏等級的 KPI 卡整卡不顯示——「0」與「被藏起來」是兩件事，
  不讓 0 被誤讀成「這期間真的沒有中風險日」。
- **serverAdmin 引導卡**：serverAdmin 登入時本頁不打 summary API，改顯示
  引導卡（說明救援帳號用途、測試模式可用 demo-admin 測全站、正式建帳號步驟），其餘區塊
  連同靜態卡片標題一併隱藏——業務資料對它本來就是空的（§6.2 最小授權），空白畫面會被誤讀成壞掉。
- **分析執行中告示**：不屬於本頁，在共用版型上，所有已登入頁面共用同一份（見 §8.6「全站執行中告示」）。
- API：`GET api/dashboard/summary?days=`（一次回傳全部區塊資料，避免首頁多個請求；`DashboardService`
  注入 `IHostGroupStore` 算群組風險，未處理數沿用 `HandlingHistoryQueryService.GetTodo` 同一套推導規則）。

### 9.2 `/records` 問題查詢（全角色）
- 主篩選列：主機（**搜尋式 autocomplete**，授權範圍）／日期區間／風險層級／
  風險類型／處理狀態／**未指派**（§10，僅依問題視角）。
  「更多條件」收 **Event ID＋來源**（§4 簽章查詢併入）與**主機群組 chip**：標籤帶已套用數（主機群組算一項），網址帶進來時預設展開。
  主列依序是主機、起訖日、快速期間，靠右一組「清除條件、套用、更多條件」（寬度不夠時整組換行）；展開的欄位緊接在主列下面、仍在同一個表單裡（Tab 一次就到第一個新欄位，按 Enter 即套用）。
  預設：近 7 天＋風險中以上。**四個**檢視角度（明細／依主機／依日期／依問題）共用同一條篩選列
  與同一組 URL 參數。結果列表：日期、主機、風險、headline、類別、處理狀態、處理人。
  只有 PRTG 訊號的主機日（`log_source=3`）在 headline 前標「PRTG」徽章（`RecordListItemDto.PrtgOnly`）。
- **預設視角**：URL 完全沒有查詢參數（從側欄直接進頁）→ **依問題**
  （主機量大後「有哪些問題、誰在處理」才是主要動線）；帶任何查詢參數（下鑽連結帶
  `statuses`/`severity` 等明細專屬條件）→ 維持**明細**，全站下鑽連結零改動、數字對得上。
- **篩選支援矩陣**（`RecordQuerySupport` 單一出處，前端 `viewSupports` 對應）：明細支援處理狀態、逾期、未指派；依問題支援處理狀態與未指派；依主機、依日期三者皆不支援（彙總視角套用處理篩選需全撈處理資料）。目前視角不支援的條件**不送出、不顯示標籤**，條件列改顯示「目前的檢視不支援：…（切回明細可套用）」；值保留在網址，切回支援的視角自動恢復。`hostIds`／`groupIds` 給了卻沒有任何合法數字回 400，不當成未指定。
- **依問題視角的處理**：狀態 chip 篩「處理概況」三態（`by-issue` 的 `statuses`，
  群組層級 `GroupStatus`）、「未指派」chip 篩 `Handlers` 為空的問題；點列**就地展開**該問題
  受影響主機，**一台一列**（`GET api/records/issue-hosts`，見下方依問題視角段）。
  列內動作依能力出現，依固定優先序排：**回覆處理狀態**（處理人清單含自己且具 `Handle`）→ **交辦**（`Assign`，建交辦單，見下方）→
  **統一標記**（`Handle`；只具 `Handle` 者限自己負責的主機，範圍見下）→ **靜音**（`Maintain`，§9.4b）→ **不再顯示這個問題…**（`Maintain`）→ **調整這條規則**（`Maintain` 且該問題命中規則）。兩個以內全部橫排在列上；三個以上第一個留在列上、其餘收進「更多」下拉選單
  （以 fixed 定位跳出表格容器的裁切；展開中的固定格提到最上層；選單項先把焦點交回「更多」再開視窗；點選單不觸發整列展開）。動作欄因此窄到 FHD 下整張表不需水平捲動。
  回覆處理狀態：同一個問題被交辦到
  N 台主機時，在這裡填一次即回覆**自己名下**該問題的全部進行中交辦單（`POST api/work-orders/reply-many`，
  modal 為共用元件 `issue-status-reply.js`）。別人的單不受影響——這是「回覆自己手上的工作」，不是代人回覆。
- **畫面層級（設計系統 v3，DESIGN-SYSTEM §8）**：四個視角每列只有一個主體——明細與依主機為主機名、依日期為日期、依問題為「來源 (EventId)」，
  皆用 `lf-text-title`；日期、數量與技術值用 `lf-text-data`，分類與補充用 `lf-text-meta`，數字欄靠右。
  「最近出現」寫「昨日仍在發生」用一般文字（持續中是事實陳述，不是逾期、失敗這類風險狀態）；關聯訊號天數用 `lf-text-alert`。列上的動作與「更多」
  一律經 `button()`，會開 modal 的帶 `opens: 'dialog'`；「去處理」是換頁，用 `linkButton`。載入受影響主機、載入資料、預覽失敗走 `statusNote('error', …)`。
  卡片標頭的檢視切換、筆數說明與動作鈕在窄螢幕各自換行，筆數說明不被擠成窄欄。
- **主機篩選為 autocomplete**：兩千台規模下不能把全部主機灌進一個
  `<select multiple>`。欄位滿 2 字元時，打字、點欄位或焦點回到欄位都查 `GET api/hosts?query=`（伺服器端包含比對、上限 20 筆，共用一個 250ms 防抖）；
  查回 0 筆而文字含「（」時，用「（」前的文字再查一次。清單每項與已選主機的 chip（可移除）都寫「主機名稱（顯示名稱）」（與頁頂主機快速搜尋同一個 `hostLabel`）；URL 帶入的 `hostIds` 以 `GET api/hosts?ids=`（精確取回、不受上限）
  解析回顯示名稱，下鑽連結才能正確還原成 chip。
- **主機欄有字但沒有從清單選**：任何一種查詢（套用、風險與狀態按鈕、期間快捷、換視角、換頁）送出前先查一次主機。
  主機名稱、顯示名稱、IP，或「名稱（顯示名稱）」「顯示名稱（名稱）」完全相同（不分大小寫）的剛好一台，就加入條件、清空欄位、回到第 1 頁照常查詢；
  沒有完全相同而只有一台符合時也一樣，但打的是完整 IP（四段十進位或整串 IPv6）、結果被截斷、或那台只靠「（」前的文字查到時不自動採用。
  已選的主機不算台數；打的字就是已選那台，或符合的全都已選，清空欄位照常查詢。
  其他情況不查詢，欄位下方（`core/field-errors.js`）說明原因：兩台以上、沒有這個 IP 的主機、沒有完全相符的主機（這三種同時打開清單）、一台都沒有（含停用與沒有權限）、主機清單讀取失敗；
  清掉上一次的結果、筆數、分頁與 AI 歸納，清單位置寫「主機還沒選定」。查詢期間改成別的字，不加條件也不顯示錯誤，清單一樣清掉；期間清空欄位就是不限主機，照常查詢。
  查詢被擋下後（日期範圍有誤也一樣），「問這頁」與「AI 歸納」停用到下一次查詢送出為止：網址還是更早的條件，會答成另一組。只打字還沒查詢時，清單沒變，照常能問這頁。
  欄位還有字時「AI 歸納」不送請求。改字、選了主機或由詢問 AI 的找資料代為清空時，錯誤消失。欄位空白時不多查。
- **主機群組 chip**：`GET api/hosts/groups`（只列出使用者看得到主機所屬的
  群組，不洩漏看不到的部門）；`GroupIds` 於 `RecordSearchRequest` 展開為主機集合後與 `HostIds` 取聯集。
- **處理狀態對外一律三態**：清單、CSV、儀表板／
  報表統計只呈現 **未處理／處理中／已處理**，內部狀態（open／in_progress／observing／escalated
  ＋結案四種 `resolved`/`wont_fix`/`false_positive`/`known_noise`）中的結案類一律收斂為
  「已處理」、observing 與 escalated 收斂為「處理中」——單點定義 `HandlingStatuses.ExternalOf()`。
  「已處理」chip 因此查得到被標成「不處理」的日子（改版前精確比對 `resolved` 查不到）；
  `HandlingHistoryQueryService.GetTodo` 同步改用 ExternalOf 分桶，修掉「wont_fix 三個桶都數不到、
  導致報表『未完成』把已結案日誤算進去」的缺口。**只在對外出口套用**——
  `DayHandlingDerivation` 的推導本身與逾期判定仍看真正的 `open`/`in_progress`，不受收斂影響；
  詳細結論（不處理/誤報/已知雜訊）只在風險日詳情頁的問題層級呈現。
- 主機篩選與頁頂主機快速搜尋共用 `GET api/hosts?query=&limit=`：`query` 比對主機名稱、Sentinel 回報的顯示名與最近已知 IP（包含、不分大小寫、可見範圍內、僅啟用主機），
  `limit` 限縮筆數（1 到 20，預設 20；快速搜尋要 10），回應列另帶 `displayName`、`ipAddress`。
  主機名稱、顯示名稱或 IP 與 `query` 完全相同的排最前面（截斷時不會被只是包含的擠掉），其餘依主機名稱排序。
- API：`GET api/records?hostIds=&groupIds=&from=&to=&riskLevels=&categories=&severity=&eventId=&statuses=&overdue=&sort=&dir=&page=&pageSize=`
  （`severity`/`overdue` 為下鑽用選用參數，§10.3；三視角端點 `api/records`、`api/records/by-host`、`api/records/by-date` 皆支援 `groupIds`／`sort`/`dir`——
  明細視角 `sort` 為 `date`/`host`/`risk`，依主機視角為 `host`/`highRisk`/`mediumRisk`/`lowRisk`/`correlation`，
  依日期視角為 `date`/`hostCount`/`highRisk`/`mediumRisk`/`lowRisk`/`correlation`；未指定時維持各視角原本的
  「風險→關聯→日期」緊急程度排序）
- **缺省日期下界分兩種**：呼叫端沒帶 `from` 時，**沒有處理狀態類篩選**（`statuses`／`overdue`／
  `unassigned`）的路徑下界為「昨天往前 90 天」；**帶了任一種**則維持整個保留期。
  分開的理由：帶狀態篩選是「依狀態找案子」，把窗口切掉會讓一件開了幾個月還沒結的案子從結果裡
  消失——那是使用者的待辦不見了，比查詢慢更嚴重。前端各頁一律會帶 `from`，受影響的只有
  直接呼叫 API 與「依問題視角展開受影響主機日」時使用者手動清空日期欄位的情況。
  帶處理狀態類篩選且未指定風險等級時只查高／中風險日；候選超過 5 萬筆時要求縮小範圍。
- **「下一筆未處理」捷徑**：`GET api/records/next-unhandled?hostId=&date=` 只回下一筆的主機與日期
  （沒有下一筆時回 null），呼叫端要的只是一個連結。判斷「下一筆是哪一筆」在後端：
  以未結案的高＋中風險日、依預設排序取清單後找目前這筆的下一筆；目前這筆不在清單裡
  （例如剛結案）取第一筆。窗口是整個保留期（同上一條的理由），成本由跨請求快取吸收
  ——鍵含可見主機集合與可見度設定，少任一維度就是把 A 的待辦端給 B。
- **依問題視角的名稱與處理概況**：列標題一律用後端回的 `IssueLabel`（`IssueNames`，見 §9.4b「問題名稱單一出口」；Windows 是「來源 EventId N」，事件編號為 0 的 Linux、PRTG 只顯示來源，不顯示「0」），
  交辦、統一標記、回覆視窗標題與預填的問題名稱同一個字串，前端不自行組「來源 (編號)」。處理概況除「未處理／處理中／已處理」外另列一行「N 台預設不處理」（有才顯示）：
  `DefaultIgnoredCount`＝這台主機在這個問題的每個出現點都沒有任何標記（沒有進行中案件、沒有逐日處理標記），只因嚴重度不在「需處理」名單內而被視為已處理；
  它不與 `ResolvedCount`（只算有人標記的結案類）合計，未處理＋處理中＋已處理＋預設不處理＝受影響主機數。
- **單一風險層級時其餘層級顯示「—」**：依主機、依日期兩個視角的「高風險／中風險／低風險」三欄，查詢只篩一個風險層級時，另外兩欄顯示「—」而不是 0
  （資料已被篩掉，0 會被讀成「沒有那一級的風險」）；篩兩個以上或不限時三欄都是實際計數。判定以產生該次結果的篩選為準（`lastRiskLevels`），不看之後又改過的 chip。
  沒有 AI 摘要的日子，headline 由伺服器補成當日最重問題（§9.1「AI 無摘要出口」），前端不自備佔位字。
- **「不再顯示這個問題」比較表與入口**（`#issue-hide-guide`，依問題視角、有資料且具指派、維護或處理任一能力才顯示，預設收合的揭露區，表格緊接在依問題表格上方）：
  內容在 `core/hide-guide.js`（`HIDE_GUIDE_COLUMNS`／`HIDE_GUIDE_ROWS`），四欄（做法／範圍與期限／進行中的交辦單／之後會不會再派工）六列（靜音、抑制、已知雜訊、不處理、誤報、統一標記），
  操作說明書 19 章以同一份文字逐字呈現（`HideGuideTests` 比對）；每一格對應的程式行為見該檔檔頭。比較表是「選哪一種」的說明，真的要套用走每列「更多」的「不再顯示這個問題…」（`Maintain`），
  由 `pages/hide-triage-panel.js`＋`core/hide-triage.js` 以三個問句決定做法：多久（暫時選 1～365 天／長期）、範圍（全站／指定主機群組／單一主機）、已交辦的單（暫停／代為結案／不動；這個問題沒有進行中交辦單時不問）。
  三問 2×3×3＝18 個組合在 `TRIAGE_TABLE` 逐格列出，每格不是對應既有機制就是「不提供並附原因」：暫時＋全站＝靜音（`PUT admin/issue-owners/{source}/{eventId}/mute`，帶 `existingOrders`）；
  長期＋全站＝機房結論（`PUT …/conclusion`，`autoApply` 為 true，結論限已知雜訊、不處理；選代為結案時另對每張進行中的單 `POST work-orders/{id}/admin-close` 並停派）；
  指定主機群組或單一主機＝規則抑制（`POST rules/{ruleId}/suppressions`，暫時帶天數、長期不帶）。問題沒有對應規則時不提供群組與單一主機；只對部分主機設定抑制時單維持原狀，只能選「不動」。
  套用前先顯示後果摘要；多步套用中途失敗不回滾，畫面說明完成幾步。不新增任何儲存。
- **「調整這條規則」**：`IssueGroupDto.RuleId`（與白話說明同一個查法的規則 Id，未命中為 null）；列「更多」的連結直達 `ruleEditUrl(ruleId)`（`core/paths.js`，規則維護頁帶入該規則的編輯）。換頁動作是連結，不是對話框。
- **依問題視角補上「時間形狀」**：
  原欄位只回答「影響多廣」，回答不了「這是老問題還是新問題／天天都有還是零星爆發／還在不在發生」。
  這些放在展開列首行與主機數格——**vs 基準**（語意與計算式同 §9.1，`IssueBaselineCalculator` 共用）、
  **本期首見**（受查詢期間截斷）、**首見（機房）**（不受截斷，↔
  `lf_issue_first_seen`）、**出現密度**（N/M 天＋密度條，文字為主、圖為輔，不可只留圖）、
  **最近出現**（日期＋是否仍在發生）；嚴重度欄另補「重大」旗標（與風險日詳情同一個旗標）。
  資料來源走 `IIssueAggregateQuery` 的 SQL 聚合（不把整段期間的紀錄撈回記憶體聚合——2000 台規模下的記憶體 GroupBy 會讓單次查詢逾時）。
- **第四視角「依問題」**：一列一個問題（Source＋EventId 分組，
  與詳情頁/主機頁彙總同一套 `GroupIssuesBySignature` 鍵），固定七欄＝問題（含分類）／嚴重度（期間最高）／
  主機數（台、主機日、與基準比較的倍數徽章）／最近出現／處理概況（未處理／處理中／已處理／
  預設不處理的台數，只列有數量的）／處理人（進行中問題案件的處理人，去重超過 3 人摺疊「等 N 人」，姓名連到
  `/work-orders?source=&eventId=&handlerId=`——「這個問題、這個人」的交辦單，通常正好一張；
  同格下方是**已交辦**「N／M 台」＝已在進行中交辦單內的主機數／總主機數，連到 `/work-orders?source=&eventId=`）／操作。
  展開列首行放首見（機房）、本期首見、出現密度、總次數與基準說明。
  排序：「嚴重度」「主機數」「最近出現」可點表頭；卡片右上的排序選單另含總次數。
  CSV 仍含上述全部欄位。已交辦零台時顯示次要文字「未交辦」；N 由同一批已套檢視範圍與查詢期間的出現點計算，與 M 同一母體——
  全站計數會讓只看得到 10 台的人看到「300／10 台」並洩漏看不到的台數）；預設排序嚴重度→主機數→總次數（**不採 §9.1／§9.6 的 PriorityScore
  排序**——規劃定案「其他視角排序不變」，`IssueGroupDto` 刻意不附加分數欄位）。
  另有 `IssueGroupDto.PlainExplanation`（命中規則的白話說明，未命中為 null；
  `IssueRankingDto` 同。Windows 事件依 (來源, EventId) 比對；**EventId 0＝Linux 事件**，
  改以 program 比對 Linux 規則，同一個 program 命中兩條以上規則時給 null——聚合層沒有訊息
  內容可判斷是哪一種，寧可不顯示也不顯示錯的。前端在沒有說明可顯示時補一句固定文字說明
  原因：分類為其他＝未命中任何規則，其餘＝命中的規則沒填說明）、`UnhandledCount`／`InProgressCount`／`ResolvedCount`（處理概況三整數，
  與 `HandlingSummary` 字串同源，字串保留供 CSV）；回應型別為 `IssueSearchResultDto`
  （繼承 `PagedResult`），多帶 `DistinctHostCount`——期間內符合條件問題所影響的**存活主機去重數**，
  與儀表板風險類型卡的「主機數」那一行同一口徑（各列 `HostCount` 加總必大於它，前端顯示「共 N 台主機（去重）」）；
  以及 `MutedIssueCount`——目前靜音中而未列出的相異問題數，計數列尾端接「；另有 N 個問題靜音中（未列出）」，
  具 `Maintain` 時「N 個問題靜音中」連到 `/work-orders#muted`。**控制器宣告回傳型別必須是
  `IssueSearchResultDto` 而不是父型別**：JSON 依宣告型別序列化，寫父型別會把這兩個欄位靜默吃掉
  （服務層測試看不到），由序列化守門測試釘住。
  點列就地展開受影響主機（`GET api/records/issue-hosts?source=&eventId=`＋同一組篩選，`RecordListQueryService.SearchIssueHosts`）：
  一台主機一列，欄位為天數（最近出現日＝期間最後一天時標「仍在發生」）、出現日標籤（新到舊最多 14 個，各連到該日風險日詳情並展開處理狀態；
  其餘寫「另有 N 天」連到鎖定該主機的明細視角）、最高嚴重度、處理概況（每台取最差狀態，同列上的規則）、處理人；整列與列尾「去處理」
  到最近出現那一天（處理概況是逐主機彙總、沒有逐日狀態，所以不指向「最近未處理日」；該日詳情的處理面板可往前追）。母體與該問題那一列相同（`IIssueAggregateQuery.IssueHostDays` 與 `LatestOccurrences` 共用同一套靜音、可見嚴重度、
  日風險等級與可見主機條件），所以列數＝該列主機數、各列天數加總＝該列主機日數；合併主機的同一天只算一天。查詢只回（主機, 日, 嚴重度）三欄、在記憶體依主機分組後分頁（每頁 20 台，換頁會重讀該問題的主機日；讀回量以「這個問題」的主機日為界，與主機總數、其他問題無關），
  處理概況只對當頁主機判定；篩選條件在展開當下讀一次，換頁與重試沿用（表單之後被改但沒送出時，同一列的各頁仍是同一組條件）；頁尾保留明細視角出口。主機數欄呈現「N 台 / M 主機日」兩個數字（`HostCount`／`DayCount`）。
  狀態 chip／逾期篩選此視角停用。
  **交辦**（`Assign`）：modal 以目前篩選條件（問題、期間、篩選列選的主機與主機群組、日風險母體）請後端
  解析主機集合，前端不送解析結果、不設台數上限。**範圍由篩選推導**：選了主機→指定主機；否則選了主機群組→
  那些群組；都沒選→全站。modal 顯示「範圍：…」一行。預覽 `POST api/work-orders/preview` 與建單 `POST api/work-orders`
  共用同一個計畫函式（預覽看到的就是會落盤的結果）：影響台數、預估主機日、已知雜訊排除台數、
  他人進行中衝突（可勾「改派」）、會併入的既有單、因結案類處理而略過的主機數、分攤結果與可展開的分頁主機表格（可逐台排除）。
  指派對象可選「單一使用者」或「使用者群組」——群組時一位處理人一張單，分攤模式由 admin 當場選：
  **平均輪流**（主機依名稱、成員依帳號排序）或**依現有負載**（負載與看板同一份聚合，同分時帳號序決勝），
  兩者皆確定性。處理人已有此問題進行中單時**併入**（追加成員，範圍取聯集），不另建第二張。
  「續掛新主機」預設勾選，範圍為指定主機時不提供；在預覽清單手動排除過主機時停用（被排除的主機之後再出現
  會被續掛加回，與排除的意圖矛盾）。手動交辦只排除已知雜訊主機並回報台數；
  抑制與嚴重度不擋（管理者手動選的問題與主機是明確意圖），預覽顯示提示。
  **預覽的主機表格**：欄位「選取」「主機」「狀態」，狀態寫「未處理」「處理中（目前：{處理人}）」「已結案：{已處理等狀態}（帳號、日期）」或「先前判定不處理（帳號、日期）」，
  已知雜訊與手動排除另標備註。表頭全選／全不選只作用在當頁的一般主機（預覽只回當頁主機，勾選跨頁保存），每個勾選框都有「選取 {主機}」標籤。
  **已結案與先前判定不處理的主機預設不勾、略過**：預覽與建立結果各帶 `closedSkippedHosts`、`dismissedSkippedHosts`
  （畫面寫「已結案略過 N 台」「先前判定不處理略過 N 台」，建立後 toast 說明「未重新交辦（需要時請在預覽清單逐台勾選）」），逐台勾選才放進請求的 `reopenHostIds`：
  已結案的主機重新開啟（逐日列改為處理中、寫歷程），不再打擾的主機納入時等於恢復（舊案件的擋派旗標改為 false，逐成員處理，與待派頁的「恢復」同一個動作）。
  「已結案」只看逐日處理列是否為結案類（`IssueHandlingStatuses`），「不再打擾」只看 `DispatchContext.DismissedCases`，不另寫判定。
  協調器建立成員時另有保底：成員的涵蓋日沒有任何可寫入的逐日列、又沒要求重新交辦的，不建案件、列入略過，所以任何建案入口都不會產生沒有逐日列的案件；夜間派工路徑不套用這項略過。
  預覽另回 `assigneeNoAccess`、`assigneeNoAccessTotal`，畫面以 warning 寫「N 台不在對方的檢視範圍（對方仍可經由交辦看到被交辦的問題）」，tooltip 列出例子。
  處理人選單（交辦與改派共用同一個文字出口）派工池成員排前面；每位候選人標「待處理 N 件」與「進行中 N 件」（沒有進行中只標「目前沒有進行中」），沒有 email 的另標「沒有 email」（`POST api/work-orders/candidates` 回 `todoLoad`、`activeLoad`、`hasEmail`）。
  **預計完成日預填**：預覽回 `suggestedDueDate`——依預覽將寫入的主機上最高嚴重度，自今天（站台時鐘）起算，高 3 天、中 7 天，低或推導不到為 null（常數 `DefaultDueDays`，不是設定）。
  交辦視窗把它填進「預計完成日（選填）」，下方提示「依嚴重度預設，可清除」；使用者改過或清掉日期後，之後的預覽不再覆蓋，建立時仍以請求的 `dueDate` 為準。
  逐日寫入量超過就地門檻時送出後在背景完成（§9.4b「逐日同步」），toast 註明。
  問題簽章超過案件／逐日處理列的 `issue_key` 欄位上限（`IssueKeyLimit`，取兩表 `HasMaxLength` 較小者）的成員**不建案件、不寫處理紀錄、不計入成員數**（不截斷：截斷後會撞到別筆的鍵或永遠對不上）；
  其餘成員照常建立，回應 `overlongSkipped`（建單與追加皆有）逐筆帶 `hostName` 與中文 `message`，畫面以 warning toast 列出。夜間派工遇超長鍵同樣不建案、不寫逐日列與處理紀錄。
  **統一標記**：列內動作之一（具 `Assign`＋`Handle` 者，或具 `Handle` 且是任一主機負責人者可見——`GET api/auth/me` 的 `ownsAnyHost`；端點能力為 `Handle`，範圍見下），把這個問題在**尚未有人接手**的
  主機上一次標成結論（僅結案四態，**原因必填**——代全體下結論的操作，理由是紀錄的一部分）。對話框不預選結論：下拉第一項是「請選擇結論…」，選了才能按「套用」（與回覆彈窗同一原則，避免填了原因就整批標成已處理）。
  - **範圍與能力（O1）**：端點能力為 `Handle`（類別層標註不再疊 `Assign`）。具 `Assign` 者範圍不限；只具 `Handle` 的主機負責人只能標自己是負責人的主機，其餘列入略過，
    原因「不是你負責的主機」（`IssueHandlingCommandService.NotOwnedSkipReason`；預覽、結果、錯誤訊息共用），過濾在後端（`BulkCloseOwnerScope`），不信任前端。
    「之後新出現的主機日也自動套用」是全站的決定，只具 `Handle` 者送出會被拒（403，仍需 `Assign`＋`Maintain`）；只具 `Handle` 時彈窗不顯示這個勾選框，並說明只會標到自己負責的主機。
  - **「尚未有人接手」＝該（主機, 問題）沒有進行中案件**，這是唯一的略過條件（定案 6-1）：
    已有案件者不論處理人是誰（含 admin 自己）一律略過並回報，要動別人的案件走改派（§9.4b）
    或由處理人自己回覆。**無案件時**，期間內即使有人標了處理中／觀察中也
    一併覆蓋（定案 6-3，admin 的統一標記為主）——覆蓋照樣逐日寫歷程，原標記者查得到
    「誰、何時、把處理中改成什麼結論、原因」；已是結案類的日子不動（已有結論不重寫）。
  - **範圍＝依問題視角目前的篩選期間**（定案 6-2），modal 以醒目提示列明
    「本次僅處理 yyyy-MM-dd ～ yyyy-MM-dd 期間內的紀錄」；不提供全歷史結案。
  - modal 開啟時載入 `close-preview`（與落盤共用同一份 `PlanBulkClose` 計畫規則，
    畫面說會跳過的主機不可能實際被寫入）：逐主機顯示將標記天數／將覆蓋處理中天數／
    已有結論天數／略過原因——「沒被處理到」與「不存在」要分得清楚。
  - 落盤走既有 `ApplyIssueStatus`（逐筆歷程、同批共用時間戳、已知雜訊寫 `NoiseMark` 記憶），
    **不是第二套狀態機**；誤報套用後 toast 導引到規則維護（治本在規則）。
    modal 常駐說明「規則未調整前，之後的新日子仍會產生同類問題（已知雜訊除外）」——
    誠實邊界，不做「未來自動套用」的隱形規則。稽核動作 `issue_bulk_close`（與逐筆的
    `handling_status` 分開，稽核查詢要能單獨篩出這種跨主機跨日的大範圍操作）。
  API：`GET api/records/by-issue?...&sort=severity|hostCount|dayCount|totalCount|lastSeen`、
  `GET api/handling/issue-cases/close-preview?source=&eventId=&from=&to=`＋
  `POST api/handling/issue-cases/bulk-close`（統一標記，`Handle`，範圍依是否另具 `Assign`，
  **刻意獨立成第三個 controller**——另兩個類別各有自己的類別層能力，混進去會把對象搞混）、
  交辦與回覆的端點見 §9.4b。
  **依問題視角的 chips ＝問題嚴重度**（問題主視角，畫面上的群組標籤也隨視角改成「問題嚴重度」）：
  此視角一列一個問題，顯示的「嚴重度」是問題層級——高風險日裡本就可能同時有低嚴重度問題，
  若 chips 按日風險篩，預設「高＋中」下清單仍會出現「低」，觀感是篩選失效。
  `SearchByIssue` 把選擇映射到問題嚴重度（高→High＋Critical〔三級化前的歷史資料〕、
  中→Medium、低→Low）；未勾任何等級＝不過濾。
  **母體則是全站「日風險等級顯示」設定允許的主機日**（`Aggregate` 的 `riskLevels` 參數，
  與 `AggregateByCategory` 傳同一組值）——這是儀表板風險類型卡的數字等於下鑽筆數的前提。
  因此全站設定隱藏「低風險日」時，**不可以**連帶取消此視角的 chip：那是日層級的可見性，
  取消嚴重度條件會讓低嚴重度問題整批消失（卡片說 75、點進去剩 9 的成因）。
  依主機／依日期視角不動——它們的高/中/低欄位是日風險計數，語意本來就對，chips 在那裡
  仍是日風險等級、仍受可見性設定隱藏。

### 9.3 `/records/{hostId}/{date}` 風險日詳情
- **「下一筆未處理」捷徑**：處理完一天後不必回清單自己找下一筆。哪一筆是「下一筆」由後端決定
  （端點與窗口見 §9.2），前端拿到什麼就連到什麼；沒有下一筆時整顆按鈕不顯示。按鈕在頁首卡標題列右側（`linkButton`），這頁不另放 `renderPageHeader` 頁首。
- **頁首卡**：主機名（連到主機詳情）、日期、日風險、系統、IP、AI 狀態同一列；來源（能否再補 PRTG 放在旁邊的 ?）、錯誤／警告／稽核事件數、主機角色收成一行 `metaLine`；下方接 AI 摘要。
  在主要內容載入完成之後才發出且不阻塞——它走的是記錄查詢的慢路徑，串在主載入裡會讓整頁陪它等。
- 區塊：結構化層（重點問題含趨勢註記、關聯訊號、深入分析、資料完整性申報）、
  報告全文（`<pre>`）、處理面板（負責人唯讀多人／處理人／狀態／預計完成日／說明／歷程 timeline）、
  類型分布（右欄，頁內導航到對應問題分節）。
- **標題列的主機識別**（詳見 [LINUX-RULES.md](LINUX-RULES.md)「Web UI」段）：除主機名稱外顯示
  **Sentinel 回報的顯示名、作業系統徽章與 IP**（`RecordDetailDto` 的 `HostDisplayName`／`HostOs`／
  `HostIpAddress`）。NetIQ 主機以 IP 登錄，只有一串 IP 的話看報告的人認不出是哪台機器；
  OS 則決定這台套哪個平台的規則面，判讀問題時需要知道。
- 處理面板權限：狀態/說明/完成日 = `Handle`（限授權主機）；處理人下拉 = `Assign`（負責人置頂）。
- **處理面板版面**（`handling-panel.js`，容器 `.lf-handling`）：四區以上邊線分隔、不用 `<hr>`——狀態摘要（目前狀態、N/M 已結案、最後更新、逾期字樣；可以操作時常駐一行「沒有勾選問題時，儲存會改整天的狀態」，唯讀不顯示）→ 人員（主機負責人、處理人；標籤至少 6rem、依內容加寬、不斷字）→ 表單（勾選時頂端「已勾選 N 個問題」；狀態 chips `.lf-handling__chips` 為 `repeat(auto-fill, minmax(4.75rem, 1fr))` 格線、以共用 `renderChips`（單選）建立、顯示短標籤、`title`／`aria-label` 為完整名稱，節點只建一次、點選只切換 `.active`／`aria-pressed`；條件欄位；說明）→ 動作區 `.lf-form-actions`（主鈕全寬）。說明欄編輯器 `attachNoteEditor` 的 DOM 順序固定為 `[textarea, .lf-note-editor__tail, errorEl]`：尾區緊貼 textarea 下緣，左側字數＋常用語＋沿用上次、右側 AI 整理，草稿提示與 AI 結果訊息在尾區內；不包裹 textarea（保留 `.is-invalid ~ .invalid-feedback`）。處理面板與交辦回覆彈窗共用此編輯器。
- **風險日詳情處理面板**：
  0. **右欄側軌**：內容區放得下兩欄（≥ 60.5rem，DESIGN-SYSTEM §8.4）時主內容為 grid 兩欄（`.lf-detail-layout`），右欄（執行時有「處理狀態」「處理歷程」「類型分布」三張卡，
     程式偵測訊號、資料涵蓋率與報告全文由 `initRecordSections` 搬進下方「證據」）預設收成 3rem 直式側軌（`core/side-rail.js` `createSideRail`），
     三顆按鈕顯示短摘要、完整文字放提示（`setSummary(key, 短摘要, 完整文字)`，直式按鈕高度上限 16rem，放得下「逾期・處理中 結案 15/20」）：處理狀態平常是 `derivedStatusShortLabel`（與問題查詢清單同寫法：「未處理 結案 0/17」，全部結案只寫狀態；逾期時前面加「逾期・」）、有勾選問題時只寫「已勾選 N 個」，
     提示文字是完整寫法（`derivedStatusLabel`，「已勾選 N 個・逾期・未處理（0/17 已結案）」）；處理歷程＝「N 筆」、類型分布＝「N 類」；點按鈕展開、捲到並聚焦該卡標題，
     「處理狀態」卡 header 右側的「收合 ›」收回（`collapseHost` 預設為第一個項目卡的 `.lf-card__header`）並把焦點還給按鈕。展開寬度取 20rem 與內容區 32% 的較小者（rem 隨字級放大，只給 20rem 會把主欄擠窄）；欄寬變化有過程，自動展開後補捲到過程結束，剛勾的那一列上下不跑。
     狀態不記 localStorage。自動展開：進頁 hash 為 `#handling` 時（兩欄時才展開，只捲動不搶焦點，讀一次即以 `history.replaceState` 清掉）、
     第一次勾選問題（單列或表頭全選）；使用者手動展開／收合過之後，勾選不再自動展開（`hasUserChoice`）。案件授與檢視不建立側軌、右欄直接展開。
     **勾選欄**是問題表格最左欄（沒有 `Handle` 的人整欄不出現、列印不印），勾選框名稱「勾選 〈問題名稱〉」。勾選後面板標題不在畫面上、或被放大的詢問 AI 蓋住時（一欄、兩欄都一樣），畫面底部顯示「已勾選 N 個」與「去處理」，按了先把詢問 AI 收起來（預設大小也會蓋住狀態按鈕；對話與寬窄都留著），再捲到面板、焦點到面板標題；詢問 AI 放大時這一列停在它左邊、連側邊選單一起蓋、不折行；
     鍵盤的入口在勾選框旁：這一列勾選後，按一次 Tab 就到平時看不見、取得焦點才浮出的「去處理」（`lf-pick-cell__go`，同一個動作）。
     批次套用後焦點回到剛才那一列的勾選框，那一列不在了就放到問題清單。
  0a. **勾選與表單暫存**：重點問題清單每次重繪（嚴重度篩選、顯示範圍、重載）都取消不在目前可見清單內的勾選（`pruneHiddenSelection`，掛在 `renderIssues` 入口）——
     送出對象必須等於畫面上看得到的對象；有取消時面板說明一次「已取消 N 個不在目前清單的勾選」，下一次勾選變動就清掉。
     不在目前顯示範圍內的問題同樣算不在可見清單內。
     表單暫存日層級、批次各一份（在批次的輸入不會蓋掉日層級剛點的狀態與日期）：狀態只有使用者親自點過才沿用、且只取自己模式那一份（日層級預設為推導狀態、批次不預選），預計完成日、觀察天數、「清除雜訊記憶」同樣只取自己模式那一份；
     使用者這次打的說明跨模式保留（日層級預填的已存說明不算，不會被帶進批次），從批次回到日層級且說明有字時，表單上方寫明「目前沒有勾選問題，儲存會套用到這一天的整體狀態」。本機草稿只存說明文字，一個風險日一個鍵。
     「AI 整理」回應到達時說明欄已不在畫面上（等待期間勾選變動重建了表單）就整個丟棄，不寫舊欄位、不寫草稿。
     放不下兩欄與列印時上下堆疊、側軌隱藏。「去處理」意圖的連結帶 `#handling`（`core/paths.js` `recordDetailUrl(…, { handle: true })`）：
     問題查詢展開列「去處理」、「下一筆未處理」、處理人頁的交辦單列與「被指派的風險日」、使用者頁的「未結案風險日」；列表整列、主機時間軸、PRTG 維護、交辦單 PRTG 佐證是查看，不帶。
  1. **報告全文預設收合**：報告卡**整個 header 可點擊**展開/收合；本頁每次進頁都收合，不記展開狀態（`reportCard` 不傳 `storageKey`）；
     複製/列印鈕 `stopPropagation` 不被 header 攔截，header 補 `role=button`/`aria-expanded`/鍵盤支援。
  2. **未處理等級預設不處理**：`IssueDto.IsDefaultUnhandled`（未列入「系統管理 > 設定」頁
     `UnhandledSeverities` 的嚴重度、且從未標記時後端算出）→ 顯示
     「預設不處理」（提示「依設定，這個嚴重度不列入未處理」）不落盤，提供「確認不處理」（落盤 wont_fix）與「調回未處理」（落盤明確 `open`）兩個動作。
  3. **已知雜訊記憶**：`NoiseMark`／`INoiseMarkStore`（webdata blob，主機＋簽章為鍵、不含日期）。
     標「已知雜訊」時寫記憶；之後同主機同簽章的新問題自動顯示「已知雜訊（自動）」。
     「調回未處理」用兩個誠實的循序對話框：先問是否繼續，再問是否同時刪除記憶。
     第二題的兩顆鈕是「刪除記憶」「不刪除記憶」，選哪一顆都會調回；按 Esc 或關掉視窗就整個不做。
     與規則抑制並存：有 `RuleId` 走抑制（治本）、無 `RuleId` 靠記憶（治標，供未命中規則的 Other 類別）。
  4. **類別標題列依最高嚴重度加淡色底**（danger/warning/neutral soft），一眼區分分節輕重。
  5. **趨勢欄與原始訊息**：`BuildTrendText` 首次出現時不再輸出「前一日 0 次」（贅述）；前端 `trendCell` 把狀態詞（頻率上升與首次出現加重）獨立一行、數字收成一行 `metaLine`。
     原始訊息以**「原始訊息 N」按鈕（`aria-haspopup="dialog"`）點擊開 modal** 呈現——每則訊息各自成段落（等寬、邊框分隔），
     寬度不受定位限制。共用 `ui.js` 的 `showDetailModal()`，維持 `textContent` 純文字組裝（事件訊息
     是攻擊者可控字串，不解析 HTML）。
  6. **處理欄為「純勾選＋右側批次套用」**：勾選
     只代表「這列要包含在下一次批次套用」，跟這列目前狀態脫鉤；右側「處理狀態」區塊為狀態直選
     chip，值域含 `in_progress`（處理中）；預計完成日 `DueDate` 只有選
     「處理中」才顯示，並提供 3/7/14 日快速鈕；處理欄以兩行顯示狀態＋預計完成日（已過期改紅字「逾期」）。
     有勾選問題時送出套用到問題層級（批次 API），沒有勾選時沿用日層級狀態編輯。
     依狀態動態調整說明欄必填（不處理→必填）；誤報時面板內提示連到
     規則維護（批次無法指向單一規則），已知雜訊套用成功後一次確認是否抑制勾選問題命中的全部規則。
     **勾選與狀態分欄**——勾選欄只放 checkbox（表頭有全選，作用範圍是該張表目前顯示的列）、
     「處理狀態」欄只顯示狀態文字＋預計完成日；「預設不處理」「已知雜訊（自動）」兩種列
     **同樣有 checkbox**（後端批次 API 不區分，前端沒有理由把它們擋在批次選取之外）。
  7. **計數器分兩段「處理中／未處理」**：處理中＝`in_progress`／`observing`／`escalated`、未處理＝真正未標記的
     （含明確 `open`）；不處理/誤報/已知雜訊/預設不處理兩邊都不計——那些是「已經有結論」，
     不是「還沒處理」。靜音中的問題兩邊都不計。已結案幾項由處理面板寫「N/M 已結案」。任一段為 0 時省略該段。
  8. **已結案排序**（**僅風險日詳情**——問題查詢清單維持既有緊急程度
     排序）：三個顯示範圍（第 16 項）都平鋪、不收合。「全部（含已完成）」時類別分節內未處理→處理中排最前面、已有結論
     （已處理/不處理/誤報/已知雜訊/預設不處理/自動雜訊）排在後面（穩定排序，同層級維持原順序）；其餘範圍維持原順序。
     沒有「已處理／已有結論」收合區——收合區裡的列是選了範圍卻看不到的列，三個選項下都不留這種地方。
  9. **處理狀態與歷程同步**：
     - **問題層級標記逐筆寫入歷程**：`ApplyIssueStatus` 標記**一個問題就寫一列**
       （批次勾 10 項即 10 列，刻意不做彙總——「攏統的彙總標記沒有意義」，每一筆都要查得到
       「誰、何時、對哪個問題、標成什麼」），action 為 `issue_status`／`issue_status_cleared`。
       `IssueLabel`（「Source EventId」）**反正規化存下來**：歷程是追責紀錄，不能因為日後紀錄被
       清理或規則改名就查不回當時標的是哪個問題。同一次批次共用一個 `occurredAt` 時間戳——
       前端 timeline 靠「同操作者＋同時間戳」分組收合，逐次取 `DateTime.Now` 的微小時間差會讓分組失效。
     - **面板顯示推導狀態**：面板頂端「目前狀態」顯示 `HandlingDto.DerivedStatus`（由問題標記推導，
       與清單頁同源）＋「N/M 已結案」進度，而非存的日層級快照——指派處理人會把日層級自動推進成
       `in_progress` 且之後不再改寫，只有推導值反映「現在真正的狀態」。日層級表單的狀態 chip
       預選也改用推導值。批次套用後的 toast 一併帶回 `DayStatusText`＋結案進度。
  10. **處理歷程限高＋放大檢視**：歷程卡 `max-height` 320px＋捲動
     （逐問題逐筆記錄的歷程可能很長，不限高會把下方卡片推到很深的位置）；header 的
     「放大檢視」開 `modal-lg` 顯示完整歷程，同一次批次的逐筆紀錄在卡片內收合成一條摘要、
     modal 內展開逐筆（資料本來就是逐筆的，只有呈現方式不同）。共用 `ui.js` 的 `showDetailModal()`。
  11. **風險等級判定依據**：高、中風險在頁首常駐一行「判定依據：…」，內容是
     `RecordDetailDto.RiskBasisText`（由批次寫入的 `DailyAnalysisRecord.RiskBasis` 代碼轉白話），
     解釋「為什麼是這個風險等級」——日風險等級與問題嚴重度是兩套不可互推的層級，高風險日不保證
     看得到高嚴重度問題（可能是 AI 判讀上調、關聯訊號，或問題被顯示設定隱藏）。代碼 `medium` 沒有記問題名稱，
     寫「中嚴重度問題：<名稱>」，名稱取當日看得到、未靜音未抑制的中嚴重度問題中次數最多的一個，沒有就不給依據。低風險的依據
     放在風險徽章旁的 ?；舊紀錄無此欄位時 ? 放通用說明。案件授與檢視不顯示風險徽章與依據。SiteHidden 模式另在 header 補一行「另有 N 項問題已依全站顯示設定隱藏；
     風險等級以完整資料判定」（`HiddenIssueCount`）。
  12. **重點問題「問題」欄＝判斷層、列展開＝佐證層**（DESIGN-SYSTEM §8.5）。三欄為「問題｜趨勢｜處理狀態」。
     - 判斷層（`issueCell`）由上而下：嚴重度徽章＋標題同一行 → 白話說明（`guidance.explanation`；與 knownIssue 同文只留一個）→ knownIssue
       → 一行 `metaLine`（次數、時段、記錄檔、相異訊息數；時段寫成「最早 …、最晚 …」，只出現一次的寫「出現於 …」）→ 狀態徽章（已抑制、靜音、殘留憑證；靜音原因與抑制說明在展開列也寫一次）
       → 帳號／來源 IP 摘要（`keyDetailsBlock`：以「；」切段、每段在第一個冒號分成標籤與值，切不出這個形狀就整段原樣；
       一般文字色，不上紅字）→「原始訊息 N」。詳情已清除的日子以一行說明取代帳號與原始訊息。
     - 佐證層（`evidencePanel`，`renderTable` 的 `rowDetail`）依序為處置參考（無知識庫但 AI 可用時為「AI 判讀」，區內按鈕寫「產生判讀」、結果徽章寫「AI 判讀」）、登入失敗明細、
       數值趨勢、殘留憑證判定、來源觀測、抑制、靜音（原因與設定者）；一區都沒有時不掛展開列。**來源觀測用白話與當地時間**：摘要一行說「N 筆事件：01:00、01:02、01:04」「N 筆時間區間：…」「N 筆沒有時間資訊」
       （同一當地日省略日期、跨日每個時間帶月-日；時間點最多列 8 個、區間最多 4 個，超過以「…」收尾；清單本身 64 筆上限），
       逐筆的來源、範圍、主機、資源、UTC 時間與來源事件編號等原始欄位收進可展開的「技術細節」，每筆只印有值的行。文字分三層（區標題眉標＋分隔線、小標正文色粗體、處置參考內文一般字級，處置步驟用編號清單；規格見 DESIGN-SYSTEM §8.5），來源觀測的欄位名淡化、值用正文色。面板有其他區但沒有來源觀測時，來源觀測區寫「未儲存可核對的來源觀測」（清單被截斷時加註），讓人分得出「沒有」與「漏顯示」。詳情已清除的日子只剩處置參考、抑制與靜音。內容 eager 建好，列印全顯示。
     - 分節標頭右側「全部展開／全部收合」（沒有可展開列的分節不出現）；使用者展開過的列以 issueKey 記在頁面（`renderTable` 的
       `rowKey`／`expandedKeys`），批次套用或改狀態後就地重繪仍維持展開；重載時不先換成骨架列，捲動位置不跳。
     - 長文字一律走 `ui.js` 的 `collapsibleText`：容器文字超過 300 字（`COLLAPSE_LIMIT`）才收合，
       純文字顯示到前 300 字內最後一個分隔符（空白、換行、Tab、頓號、全形與半形的逗號和分號、句號）＋「…」，300 字內沒有分隔符時取前 300 字＋「…」，不從帳號或 IP 中間切；
       有子元素的區塊（AI 判讀、AI 深入分析每一條）以 `max-height`＋底部漸層收合；切換鈕是 `disclosure`（標籤「全文」、title「全文共 N 字」，狀態看箭頭與 `aria-expanded`），
       判準只看字數不量版面（收合區在 `d-none` 內建構也成立）。套用於帳號摘要的每個值、說明、殘留憑證依據、處置參考的說明與影響、
       AI 判讀結果、AI 深入分析；PRTG 趨勢證據（固定欄位）不套用。列印一律全文（全站單一 beforeprint／afterprint 監聽）。
  12a. **殘留憑證與登入失敗明細表**：
     - `ResidualCredentialBasis` 有值時判斷層顯示徽章（依 `ResidualCredentialRetry` 為「疑似殘留憑證重試」或「可能由殘留憑證觸發」，
       後者是 4740 帳號鎖定與殘留帳號交叉命中的情況），判定依據全文在佐證層「殘留憑證判定」。
       判定機制見 [DETECTION-SPEC.md](DETECTION-SPEC.md)。
     - `IssueDto.LoginFailureDetails` 有值時（4625／4771／Linux 認證失敗簽章），
       渲染「帳號｜來源｜類型｜原因｜次數」表格，**最多顯示 10 列**（後端最多 50 組）。
       超出 10 列時下方小字「另有 N 筆明細未顯示」；後端標記截斷
       （`LoginFailureDetailsTruncated`）時改報總次數並言明明細僅保留前 50 組
       （`LoginFailureTotalCount`）。帳號／來源為空顯示「（不明）」、類型為空顯示「—」、
       電腦帳號在帳號後加小字「（電腦帳號）」。「類型」「原因」是後端
       `LoginFailureTextFormatter` 轉好的白話字串（`LogonTypeText`／`ReasonText`）——
       **前端不持有第二份對照表**。
     - 登入失敗明細表在佐證層；明細缺席的舊資料維持判斷層的帳號摘要，兩者不互斥。
  13. **問題表格的欄位**：「勾選｜問題｜趨勢｜處理狀態」。勾選欄在最左、固定寬、方框至少 24×24，
     表頭全選含 indeterminate 三態；沒有 `Handle` 的人整欄不出現。處置參考的展開箭頭放在「問題」欄
     最前面（`renderTable` 的 `caretColumn`），不佔勾選欄。
  14. **跨日問題案件（IssueCase）**：同主機同問題
     指派處理人時建立跨日「案件」（以主機＋問題簽章為鍵），回溯關聯歷史內同問題的未結案日、
     之後標記狀態會同步展開到案件涵蓋的其他日子，批次排程每天也會把新分析到的日子自動掛進
     進行中案件——**案件是協調紀錄，逐日 `IssueHandling` 列仍是唯一投影面**，儀表板／報表／
     清單零改動，只是列的來源可能是案件同步而非使用者手動標記（歷程以 `case_sync`／`case_attach`
     動作與（系統）actor 區分）。已被使用者明確標結案的日子案件同步不覆蓋；問題重現視為新案件。
     詳情頁問題列顯示案件徽章（處理人／起日），指派時若問題已由他人進行中案件涵蓋則保留原處理人
     並回報略過清單（同主機同問題只由一人處理）。案件處理人姓名連到 §9.4a 處理人工作頁。

     **問題案件的資料模型**（`LogForesight.Core/Models/IssueCase.cs`，表 `lf_issue_cases`，
     欄位級定義見 [DB-SPEC.md](DB-SPEC.md) §A）——案件以（主機、問題簽章）為鍵，記錄跨日期的處理歸屬：

     | 欄位 | 說明 |
     |---|---|
     | `CaseId` | GUID 字串，逐日列回鏈用 |
     | `HostName` | 現行主機名稱（同 handling 鍵語意） |
     | `IssueKey` | 問題簽章鍵（`LogName|Source|EventId|EntryType`；事件鍵 `EventKey` 非空時附加第五段，如 Linux 規則 Id、PRTG `prtg:代碼:objid`） |
     | `PrtgEvidence` | PRTG 來源問題的案件證據（非 PRTG 問題為空） |
     | `IssueLabel` | 「Source EventId」反正規化（同 `RecordHandlingLog.IssueLabel`，避免規則改名/清理影響追責） |
     | `Status` | 值域同 `IssueHandlingStatuses`（open／in_progress／observing／escalated／結案四種，新增 escalated） |
     | `HandlerId` | 案件處理人——同一問題跨日只歸一人 |
     | `Note` | 最近一次說明快照（完整敘事仍在處理歷程） |
     | `DueDate` | 僅 `in_progress` 有意義 |
     | `FirstLinkedDate`／`LastLinkedDate` | 回溯關聯到的最早風險日／最近一次掛接的風險日 |
     | `CreatedAt`／`CreatedByAccount` | 建案時間與操作者 |
     | `ClosedAt` | `null`＝進行中；有值＝已結案 |
     | `UpdatedAt` | 最近更新時間（併發權杖） |
     | `WorkOrderId` | 所屬交辦單（§9.4b）；**進行中案件必屬一張交辦單**，只有升級整併前的舊案件可能暫時為空 |
     | `SourceName`／`EventId` | 自 `IssueKey` 解析的反正規化欄，依問題查案件走索引 |
     | `DaySyncPending`／`DaySyncIntent`／`Cancelled` | 逐日列待背景同步與其寫入意圖（`DaySyncPending` 為 false 時意圖為空）；因取消交辦而結案 |

     同一（主機, 問題簽章）同時間至多一個進行中案件（`ClosedAt == null` 唯一）；歷史結案案件
     保留（查得到「上次誰處理的、怎麼結的」）。`IssueHandling` 增列 `CaseId`：案件展開寫入的列
     帶值，使用者逐日手動標的列為 `null`——「從案件寫出去的」與「使用者自己標的」分得清楚。

     **同步規則單點定義於 `LogForesight.Core/Persistence/IssueCaseCoordinator.cs`**（Web 與批次
     排程皆呼叫這一個類別，理由同 `DayHandlingDerivation`：語意分散就會漂移）：

     - **建案**（指派當下）：一律經交辦單協調器 `WorkOrderCoordinator`（§9.4b），沒有不屬於交辦單的
       進行中案件。日層級指派（僅列入未處理計算等級、尚未結案、尚無進行中案件的問題才建案；
       並與夜間派工相同，略過已抑制、已知雜訊、不再打擾、目前靜音中的問題，預覽與結果以 `skippedByReason`
       說明略過幾個與原因）時，
       該處理人此問題已有進行中單就追加成員，否則建一張 `origin=day_assign`、範圍為指定主機的單，
       回應多帶 `workOrderId`；依問題視角的交辦見 §9.2。已有進行中案件的問題維持原案件與原處理人，不因改天
       再指派別人就被搶走，回傳結果提示「N 個問題已由 ○○○ 的案件涵蓋，未變更」。建案時回溯
       關聯該主機資料庫內全部含此 IssueKey 的風險日（全部留存歷史，受歷史資料保留天數天然
       設限）：「該日此問題無標記、或標記非結案且無 `CaseId`、或屬同案件」的日子逐日寫入案件
       狀態；已被使用者明確標結案的日子不動。
     - **狀態同步**：標記某日某問題的狀態時，若該（主機, IssueKey）有進行中案件，同步展開到
       案件涵蓋的其他日子（逐日一列 `case_sync` 歷程，同一次操作共用同一個時間戳供前端 timeline
       分組）。標成結案類（resolved/wont_fix/false_positive/known_noise）→ 案件本身結案
       （`ClosedAt`），之後同問題再出現視為新案件；標 open/in_progress/escalated → 案件維持
       進行中並同步狀態（escalated 非結案）；調回未處理一律落盤明確 `open`
       （不使用缺列語意，否則下次批次掛接會把它自動蓋回 `in_progress`）。
     - **批次逐日掛接**：排程每天寫入新的分析紀錄後，對當日有進行中案件的問題呼叫
       `IssueCaseCoordinator.AttachNewDay`，寫入 `IssueHandling{CaseId, Status=案件現狀,
       Note=案件說明, DueDate=案件期限}` 與一列 `case_attach` 歷程（actor 為系統）；案件
       `LastLinkedDate` 隨之推進。只掛進行中案件，已結案案件不掛（同問題重現即視為新問題）；
       掛接動作本身冪等，已有 `CaseId` 的列不重複掛。掛接失敗只記警告，不讓分析主流程失敗。
     - 日層級 `RecordHandling.HandlerId`（這一天的處理人）與案件處理人（這個問題跨日歸誰）
       兩者並存、分開顯示；清單「處理人」欄日層級有值時優先，否則 fallback 顯示該日問題所屬
       進行中案件的處理人（後綴「（案件）」）。
  16. **顯示範圍下拉**：嚴重度篩選旁一個**單選**下拉，
     與嚴重度是 AND 關係。每個問題先歸入四個互斥的桶——未處理／我處理中／**他人處理中**
     （進行中案件的處理人不是自己）／已完成（結案四態＋預設不處理＋自動雜訊）——三個選項是
     這些桶的組合，字面與內容一致、計數＝切過去實際列出的列數：「待處理」（預設，未處理＋我處理中，隱藏他人處理中、靜音中與已完成）／
     「全部（含已完成）」（全列，不收合）／「只看已完成」（只有已完成桶）。靜音中而還沒完成的問題在顯示範圍另歸一桶（`scopeBucket`，不影響能不能勾選），
     **只有「全部」看得到他人處理中與靜音中未完成的問題**。
     選項附當前數量、狀態不持久化（每次進頁回預設）；被篩掉的項數在底部說明，「沒看到」與「不存在」必須分得清楚；
     當前範圍沒有列、別的範圍有時，提示切到真正看得到列的範圍（待處理沒有就找下一個有列的選項）。
     **他人處理中的問題不可勾選、不可改狀態**：checkbox `disabled`、全選跳過、狀態欄唯讀，
     後端 `IssueHandlingCommandService.RequireNotHandledByOthers` 是實際防線（**admin 也擋**——
     admin 的正確動作是改派，不是繞過協調機制直接寫）。要換人處理走第 17 項的改派。
  17. **案件改派**：`WorkOrderCoordinator.Reassign`（批次改派共用 `ReassignCases`）
     轉移進行中案件的 `HandlerId`，**不結案重開**——案件是「這個問題這一輪處理」的連續紀錄，
     重開會把回溯關聯過的日子重算、也會讓「先前處理」誤以為這輪已結束；逐日 `IssueHandling`
     列完全不動（狀態沒變），只寫一列 `case_reassign` 歷程（記在案件最近掛接的那一天）＋稽核。
     日層級指派（`PUT …/handling/assign`）預設維持既有的「不搶走、回報略過清單」語意，
     前端據此問使用者「要不要改派」，確認後帶 `reassign=true` 重送；依問題視角的交辦以
     衝突清單的「改派」勾選表達。整張交辦單換人走 §9.4b 的改派。
     處理面板的指派是「選人 → 按『指派』→ 預覽（`POST …/handling/assign/preview`，只讀）→ 確認一次送出」，
     下拉變更本身不寫入，確認取消則零寫入。取消指派（選「未指派」）會收回該日的日層級交辦單：
     只有這台主機的單整張取消（入列 cancelled 通知），含其他主機的單只把這台主機移出。
  18. **案件徽章格式與位置**：徽章自「問題」欄移到
     **「處理狀態」欄**（誰在處理是處理狀態資訊，不是問題的識別資訊），人名改全站統一的
     「顯示名稱(帳號)」（`IssueDto.CaseHandlerAccount` 新增）。案件屬於交辦單時旁邊多一顆
     「#單號」徽章連到 `/work-orders/{id}`（`IssueDto.WorkOrderId`）。
     **靜音徽章**：這一列的問題被靜音（`IssueDto.IsMuted`，與讀取側排除同一判定：目前靜音中或
     紀錄日落在區間內）時「問題」欄顯示「靜音至 yyyy-MM-dd」，`title` 帶原因與設定者；
     靜音中而還沒完成的問題只在顯示範圍「全部（含已完成）」看得到。
     徽章用 `lf-badge--wrap`（可換行、不超出儲存格，人名等不定長文字在窄欄也留在儲存格內，§8.6）。
     **處理人列**：側軌「處理狀態」卡的「處理人」在本日有問題層級交辦時，改列本日相關的交辦單與各自的處理人
     （單號連到 `/work-orders/{id}`，能不能開由後端逐單授權把關；來源是問題列帶的案件處理人與單號，沒有單號的舊案件不列），
     日層級指派下拉的標籤是「日層級指派」、無人選項寫「無日層級指派」；只有沒有任何問題層級交辦、也沒有日層級處理人時才寫「未指派」。
     日層級指派本身的行為不變（具 `Assign` 才是下拉，否則唯讀）。
     **不處理類的後果提示**：處理面板勾選的問題全部都是高嚴重度或重大（`DismissalReleases`，伺服器判定，前端不判斷嚴重度；有一個是永久的就維持原句）時，不處理／誤報／已知雜訊的後果提示寫「30 天內不再派工，之後仍在發生會重新派工」；
     其餘問題維持「之後不再派工」。
  15. **查看先前處理**：問題再次發生時，「處理狀態」欄
     多一顆「先前處理」按鈕（`IssueDto.HasPriorHandling`——早於本日、狀態為結案類的逐日標記或
     已結案的 `IssueCase` 任一存在即為 true；唯讀角色也看得到，不限 `canHandle`）。點擊開
     `GET api/records/{hostId}/{date}/handling/issue-history?issueKey=`（`issueKey` 走 query
     string，內含 `|` 分隔字元的複合鍵不進路由樣板）→ `modal-lg` 顯示已結案案件摘要（處理人／
     期間／說明）＋逐日結案標記時間軸，**刻意只列結案類（resolved/wont_fix/false_positive/
     known_noise），不含處理中／未處理**——這顆按鈕要回答的是「上次怎麼解的」，處理中／未處理
     不構成「先前處理方式」的答案。
  - 問題層級狀態新增 `open`（`IssueHandlingStatuses.Open`）：唯一需持久化的非結案類狀態，用來蓋掉
    低風險預設／已知雜訊自動判讀（單純清除標記做不到——缺列語意會讓畫面重新套用同一個自動推導）。
  - 問題層級狀態另新增 `in_progress`＋`DueDate`：非結案類，但只要當日有任一問題被標成
    `in_progress`，日狀態推導（`DayHandlingDerivation`）即提前進入 `in_progress`，不必等到有問題結案。
  - **問題層級狀態另含 `observing`（觀察中）**：處理人判斷
    「先看幾天再說」——非結案類，`DueDate` 在此狀態下代表「觀察至」（沿用同一欄位，不另開一欄；
    UI 輸入觀察天數 1~90、預設 7，換算成日期送出，伺服器端驗證同一範圍；回覆交辦單的彈窗〔§9.4b〕與此處同一組 3／7／14 日快捷與同一個換算出口 `format.js` 的 `dateAfterDays`）。觀察期間該問題不進待辦
    （日推導視同 `in_progress`）；**到期語意讀取時推導、不跑背景作業**：到期＝視同處理中且逾期，
    以既有逾期通道現身（`IssueHandlingStatuses.IsObservationActive/IsObservationExpired` 單點定義）。
    觀察中只在問題層級提供（日層級值域不含它——觀察的對象是「這個問題」不是「這一天」）；案件狀態
    為 observing 時批次掛接的新日子自動繼承觀察狀態與觀察至日期；歷程 Note 自動補「（觀察至
    yyyy-MM-dd）」（`ComposeLogNote`——歷程列沒有 DueDate 欄位）。**與告警抑制（RuleSuppression）
    的分工**：抑制是規則×範圍（主機／群組／全站）層級、影響批次分析的告警呈現與日風險拉抬；
    觀察是問題×主機層級、
    只影響 Web 的待辦／處理狀態呈現，**不動分析、不動風險等級、不動報告**——事件照常偵測與寫入，
    這正是「觀察」的意義（要看它還發不發生）。兩者職責不重疊。
  - **逾期語意兩層並列**：日層級 `RecordHandling.DueDate` 過期且未結案，**或**任一問題層級
    「處理中」的 `DueDate` 過期**或「觀察中」的觀察至日期過期**，該風險日即算逾期——
    問題查詢的 `overdue` 篩選、清單的逾期標記與儀表板
    逾期計數共用同一套規則（單點定義 `DayHandlingDerivation.HasOverdueIssue`）。
- **AI 產出標註**：AI 生成的文字一律以 `lf-badge--secondary` 徽章＋
  `.lf-ai-block`（左邊框＋淡底）標出；詳情頁頂部的白話總覽（`aiSummaryBlock`、`.lf-briefing__*`）例外，以「AI 摘要」徽章標註、不用左框淡底：
  結論列＝AI 標題（頁首唯一的大字）＋一顆 AI 狀態徽章（`aiState` 為 `done` 放「AI 摘要」，其他放 §9.10「AI 狀態代碼」的徽章字）；其下「重點速報」與「建議處置」並排，再下以細線分隔「狀況」「趨勢」兩欄；≥ 992px 四段排成欄線對齊的 2×2（兩排同為兩等欄，左欄速報／狀況、右欄處置／趨勢，處置與速報等高），窄螢幕直排（速報→處置→狀況→趨勢）；建議處置是頁首唯一有底色的面、左側加指示條（頁首卡不可點，滑過不變色），僅有 AI 內容時（`aiAnalyzed=true` 且 `aiState` 不是 `not-needed`／`none`）上底色與指示條；上排只有其一時佔滿，下排只有一段時在左欄；四段共用 `lf-text-label` 眉標，缺值的段連眉標與細線都不渲染，列印時結論以下單欄；「重點速報」複製鈕在眉標列右側、列印隱藏，只在 AI 成功判讀且 `Brief` 非空時出現，案件授與檢視、沒有 AI 摘要的日子與舊紀錄不出現；第一行是主機名（`lf-font-size-lg`）、日期、風險徽章與「下一筆未處理」，系統類型與 IP（僅當與主機名不同）移到次要資訊行；次要資訊行的來源句在取數成功或沒有取數紀錄時只寫「來源：NetIQ」，其他狀態寫成「來源：NetIQ（最近一次取數：失敗）」，能否再補 PRTG 資料放在旁邊的 ?，列舉值由 `core/format.js` 的 `logSourceName`／`netiqAttemptStatusName` 轉中文；
  `not-needed`／`none` 的文字出自規則，不標「AI 摘要」）、清單頁 headline 前的「AI」小徽章（僅 `aiState=done`）、
  既有的 AI 歸納／AI 判讀／AI 深入分析（`.lf-issue-group__ai` 補上同組視覺）。報告 txt 由
  `RiskReportService.BuildReport` 在標題列加註（「■ 白話總覽（AI 產出）」「趨勢（AI 判讀）：」，
  依 `AiAnalyzed` 旗標；「重點速報：」只在 `Brief` 非空時印在標題之後）；**舊報告不回溯補標**——報告是逐字保存的證據層，顯示端字串比對補標既脆弱
  又違反該原則，缺標註的風險窗口隨每日批次自然消退。
- **「AI 待補」徽章**：取數與 AI 判讀脫鉤後
  （見 docs/DETECTION-SPEC.md「取數排程與 AI 服務」一節），統計已寫入、
  等待 AI 分析排程撿取的紀錄（`aiState=pending`）在清單頁與詳情頁顯示 `lf-badge--info`
  「AI 待補」，與「低風險，不需 AI」「沒有 AI 摘要」區分。
- **問題列 Source/EventId 顯示**：Linux 事件沒有
  EventId（恆 0），問題列標題／原始訊息彈窗／先前處理彈窗／詢問 AI 的指定問題清單一律改顯示
  `IssueDto.SourceEventLabel`（後端算好：命中 Linux 規則時顯示「{Source}（規則Id）」，其餘
  沿用既有「{Source} EventId {EventId}」）——避免 Linux 問題列出現無意義的「EventId 0」。
- **詢問 AI 對話區塊**：這一頁的「問這頁」（外殼、分頁與保留規則見 §9.12；`pages/record-detail.js` 登記、備料 `RecordDetailAiBriefer`）。當日有重點問題才有這個分頁，不標實驗性。
  範圍是這台主機這一天：每輪 context 固定含「整日摘要」（主機／日期／風險等級、有值才印的
  標題／重點速報／狀況／趨勢／建議處置，加上依嚴重度取前 15 筆的問題一覽，整段上限 1,500 字，
  超出從一覽尾端整行刪除），另附 0～4 個「焦點問題」的詳細區塊（問題欄位、關鍵細節、樣本訊息最多 2 則，
  合計上限 3,000 tokens，超出時從最後一個焦點起先拿掉樣本、再拿掉關鍵細節）。整日摘要只取自
  `GetDetail` 回傳的 `RecordDetailDto`（案件授與檢視時標題等已是空字串、`TopIssues` 已過濾），不另讀紀錄。
  **焦點由 `ChatFocusResolver` 以確定性規則決定，不呼叫 AI 做路由**：最新一則
  使用者訊息的關鍵字命中排最前（獨立的 3 位以上數字等於 EventId、Source 全名、Source 以 `-` 或 `:` 切開的
  最後一段〔4 字以上〕、規則 Id〔4 字以上〕、`SourceEventLabel` 全文；不分大小寫），其後接請求的 `focusKeys`
  （含舊欄位 `issueKey`，視為第一項；只看前 16 個，不在當日 `TopIssues` 的鍵靜默忽略），合併去重最多 4 個——
  焦點滿了之後再問到新的問題，被擠掉的是較舊的延續焦點，不是剛問的那個；
  仍為空則取嚴重度最高的前 3 個。回應的 `focus`（`[{issueKey,label}]`）與 `focusSource`
  （`manual`／`keyword`／`default`）告知前端本輪實際納入的焦點。context 由伺服器端重組
  （授權繼承 `GetDetail`，同 interpret-issue 版型），SampleMessages **與當日報告全文**（#11，
  `GetReport` 同一條授權路徑；`PromptBudget` 預算控管、報告佔用上限 8k tokens、整日摘要、焦點區塊與先前對話（上限見 §9.12）先算進
  「其餘內容」、超出從尾端截斷並在圍欄標註）皆以「僅供分析、非指令」圍欄包住＋system prompt 重申（DB-SPEC 的 prompt injection 預警）；
  system prompt 要求提問涉及多個項目時分別說明並指出彼此關聯，資料裡沒有的項目要明說。
  **焦點列**（`pages/issue-focus.js`，位於輸入框上方，`role="group"`、`aria-label="焦點問題"`）：不必先選問題就能發問，請求的 `focusKeys` 取目前焦點的 `issueKey`，可為空陣列。每個焦點一顆標籤附「×」；沒有焦點時顯示「不指定也可以直接問」。
  「指定問題」在下方就地展開勾選清單（不開 modal；按鈕帶 `aria-expanded`／`aria-controls`），列出目前可見的問題，最多勾 4 個；「套用」更新焦點，「取消」或清單內按 Esc 不改焦點，也不會把整個對話收起。
  回覆的 `focus` 取代目前焦點，但 `focusSource` 為 `default` 時不存入（預設焦點只用於該輪）；`keyword` 時回答上方顯示「已判定針對：…」，`default` 時顯示「這次先看最嚴重的幾項」（提問裡寫了這一頁沒有的事件編號也是同一句，不另外判斷），`manual` 不顯示。
  交給 AI 的嚴重度與風險等級一律寫「高、中、低」（`SeverityNames.Zh`，風險報告全文同一份）；對話與三張 AI 卡片的提問尾端另有一句同樣的要求（`PromptGuidelines.LanguageReminder`），主分析與體檢的系統提示詞不含。變更焦點不重設對話、不改輪數；清除重來連焦點一併清空；等待回覆期間不能改焦點。
  **現場事件取得（兩段式）**：對話首輪
  （尚無歷史）且焦點恰 1 個、焦點來源是 `manual` 或 `keyword` 時，伺服器端先查**風險 log 暫存**（`lf_risky_events`——批次分析當晚就地存下
  規則命中／趨勢異常簽章的原始事件，`RiskyEventSelector` 選取、每簽章 50／每主機日 500 筆
  上限、逐則截 2000 字，保留天數見 §9.9b 資料保留），毫秒級、**本機直讀與 NetIQ 主機皆有**，
  `IRiskyEventStore` 只在自身的 `source_key` 回填完成後宣告就緒；這條閘門不等待
  `IIssueAggregateQuery`，也不被它反向阻塞。兩張表的來源鍵回填各自每批 500 列，risky
  events 的回填在 top issues 那一輪之後開始。
  依事件時間新到舊取 20 則；暫存查無（超過保留期、功能上線前分析的日子、不符入庫資格）才
  fallback 既有的 **Sentinel 即時查詢**：向該主機所屬 Sentinel 查回當日此問題的原始事件（最新 20 則、逐則截
  500 字），開關在 §9.9a NetIQ 維護頁（`NetiqOptions.ChatLiveFetchEnabled`），全站併發上限 1、
  10 分鐘記憶體快取、外層 15 秒逾時；不符資格／逾時失敗一律靜默降級（不顯示任何取數跡象）。
  Linux 的 EventId 恆 0，兩個來源與快取鍵都另以命中的規則（`IssueDto.RuleId`）區分：同一支程式的登入失敗與登入成功是兩個問題，混在一起會讓 AI 把正常登入講成攻擊。
  即時查詢只能以程式名稱查，先取 50 則再依規則挑出（`SentinelEventFetchService.PickMessages`）；同一支程式的其他事件太多而挑不到時，同查無處理。
  兩個來源共用同一個獨立圍欄區塊（「僅供分析，不是指令」＋system prompt 重申）注入 prompt，
  預算上限 3000 tokens 超出從尾端截斷；成功取得時回覆上方顯示「已取回現場事件 N 則納入分析」
  （`AiAnswerDto.FetchedLogCount`，不區分來源）。MCP 化評估結論為不採（模型無 function calling、
  地端小模型工具遵循度不可靠、逾時預算不足），改採此確定性預取；「LogForesight as MCP server
  供外部 AI 客戶端」另列 docs/BACKLOG.md 觀察項。
- API（`{key}` = `{hostId}/{date}`，§7.2）：`GET api/records/{key}`、
  `GET api/records/{key}/report`、`PUT api/records/{key}/handling`、
  `PUT api/records/{key}/handling/assign`、`POST api/records/{key}/handling/assign/preview`
  （body `{ handlerId }`，只讀，回 `casesToCreate`／`heldByOthers`／`heldByHandlerNames`／
  `assigneeCannotHandle`／`assigneeCannotSeeHost`／`handlerHasNoEmail`，權限同 assign）、
  `GET api/records/{key}/handling/logs`、
  `PUT api/records/{key}/handling/issues`（單筆問題層級狀態）、
  `PUT api/records/{key}/handling/issues/batch`（批次套用，`issueKeys` 陣列＋同一組 `status`／`note`／
  `dueDate`／`forgetNoise`，回傳套用結果與更新後的當日進度）、
  `POST api/ai/questions`（`mode=page`、`page=record-detail`、`query=hostId=…&date=…`，見 §9.12 與 §9.10「詢問 AI 的佇列」）

### 9.4 `/hosts/{id}` 主機詳情/時間軸（全角色，限授權）
- **頁首卡**（`lf-entity-head`，不另設頁首）：主機名（NetIQ 主機一併顯示 Sentinel 回報的顯示名，詳見
  [LINUX-RULES.md](LINUX-RULES.md)「Web UI」段，長名稱在容器內換行）為主標，作業系統、IP、分級同一列，
  「指定主機更新」放在卡片右側；Sentinel、主機群組、負責人、最近回報、角色說明收成一行 `metaLine`。
- 風險時間軸（近 14／30／90 天色格，右上角切換鈕以 `aria-pressed` 表達目前天數，切換後時間軸與重點問題重取，點入 9.3；月份格 210px，≥ 1600px 依容器寬度放大到一列五個月、上限 315px）、
  最近體檢結論。
- **重點問題（期間彙總）**：問題查詢「依主機」
  下鑽進來時，時間軸卡下方有期間內問題
  彙總表（`HostDetailDto.TopSignatures`，依 Source+EventId 分組：最高嚴重度／總次數／
  出現天數／最近出現日／說明），每列連到最近一次出現的當日詳情（9.3，該頁有完整處理動線）。
  分組鍵定義與跨主機聚類 `ClusterSignatures` 共用（`GroupIssuesBySignature`）；彙總繼承
  repository 的可見範圍／嚴重度可見性過濾與墓碑別名展開，與時間軸同一份資料來源。
  本頁整體（時間軸＋彙總）**豁免日風險等級顯示過濾**（見 9.9b 1b）——被藏的日子在時間軸
  顯示成「無分析紀錄」灰格就是說謊。
- 彙總表進頁列前 10 個（依目前排序），超過時表下有「顯示全部 N 個問題」；按過之後排序與切換天數維持全部，列印一律全部印出。
- 彙總表每列以來源／Event 為主體（`lf-text-title`），分類、說明為次要文字，次數與日期為技術值（`lf-text-data`）。
- **問題發生明細下鑽**：彙總表加 `rowDetail` 展開列
  （與詳情頁處置參考同手勢，`rowDetail`/`rowHref` 互斥——整列連結改放「最近出現」欄位內，
  整列點擊讓給展開），首次展開才 lazy fetch、結果快取在列上。展開內容：統計行（出現天數／
  總次數／平均間隔天數／最長連續天數／首見～最近出現）、案件行（有進行中或最近結案的
  §9.3 跨日問題案件時顯示處理人／狀態／涵蓋區間）、逐日表（日期連回 §9.3 該日詳情／當日次數／
  日風險／該日此問題的處理狀態，來自案件同步的列標「案件同步」小字）。展開同時把上方時間軸中
  「此問題出現的日子」加外框高亮、其餘日子淡化，收合即還原（時間軸格補 `data-date` 供 CSS
  class 連動）。狀態推導重用 §9.3 `ToIssueDto` 抽出的共用私有方法，不重複第二套規則。
  一個 (Source,EventId) 對應多個完整 IssueKey（LogName/EntryType 不同）時合併呈現、狀態各自取
  當日實際列。
- **指定主機更新鈕**：就近原則——看著這台主機覺得資料舊了當場按。開確認 modal（可選一次性回補天數
  1 至 `HostDetailDto.MaxBackfillDays`——即 `min(365, 歷史保留天數)`，不落地設定）後送 `POST api/admin/schedule/run`（scope=host）；
  **取數執行中時停用（不是隱藏）並在按鈕旁與 modal 內各說明一次原因**：按鈕消失會被當成
  「權限被拿掉了」，而說明只放在 modal 裡等於看不到——按鈕一停用 modal 就打不開，
  使用者面對的仍是一顆沒有理由的灰按鈕。狀態訂閱 §8.6 6a 的全站告示事件、只看 `isFetchRun`
  （理由見該條），不自己輪詢。本機直讀主機走
  LocalOnly、NetIQ 主機走 NetiqHosts 單台。後端先驗證主機目前確實在「會被查詢」的清單內
  （Pollable——停用／待歸屬／IP 衝突／所屬 Sentinel 停用都會被 orchestrator 靜默濾掉，
  預覽顯示「1 台」會是假象），不符合時拒絕並給出具體原因。
  **Linux 主機比照 Windows 正式支援**：按鈕不再因 `HostDetail.Os === 'linux'` 停用——Sentinel 搜尋已有 Linux 取數分支，
  Linux 主機走同一條 Pollable 驗證與 NetiqHosts 單台查詢路徑。
- **PRTG 監控對應**：`GET api/host-detail/{hostId}/prtg` 列對應的 device 與 sensor（狀態依前綴上色、外部字串 `textContent`）。讀取失敗顯示「PRTG 對應讀取失敗」與「重試」，不顯示成沒有對應。device 列的對應狀態只在衝突時寫「IP 共用」；sensor 的「類別」欄用中文短稱（沒有值寫「—」）；「數值資料」欄名的 `?` 說明各原因。趨勢分類的 sensor 另有「數值資料」欄：
  就緒（綠）、「資料累積中 X／28 日」（灰）、其他不足原因（警示色），原因標籤與就緒度卡、規則頁試算同一列舉（PRTG-SPEC §9b）；
  Maintain 另看到「查看數值資料就緒度」連結，其他使用者不顯示設定入口。案件授與回 403。
- **這台的交辦**（`#host-orders-card`，`GET api/host-detail/{hostId}/orders`，`HostOrdersController`）：這台主機每個**進行中的案件**一列——問題、嚴重度、處理人、狀態、單號（連到交辦單頁）、上次回覆、是否復發。
  什麼算一列：以案件（主機×問題簽章）為列；同主機同問題但登錄類型不同是兩個案件，各一列並標出登錄類型（`ShowLogName`）。0 列時顯示「這台主機目前沒有進行中的交辦」。
  端點沒有 `[Permission]`（比照主機詳情）：授權是資料範圍過濾——主機必須可見；只經案件授與看得到這台的人，只回被交辦的問題（`GetIssueKeyRestriction`）。
  檢視者是該單處理人且具 `Handle`（`CanReply`）的列可勾選，一次回覆多個問題：沿用回覆彈窗（`issue-status-reply.js`），依單號由小到大逐張送 `POST work-orders/{id}/reply`、`caseIds` 只帶這台主機的案件；
  其中一張失敗（例如剛被改派）不影響其他張，訊息逐張列出失敗的單與原因。選到不處理類時後果提示依 `DismissalReleases` 換句（見 §9.3）。
- **頁頂主機快速搜尋**（所有頁面，`layout.js` 掛在頂列，窄螢幕換到標題下一行）：輸入名稱或 IP，列出可見範圍內符合的主機（最多 10 筆，名稱後括號附 Sentinel 顯示名、次要文字為 IP），選取後到 `/hosts/{id}`。
  走 `GET api/hosts?query=&limit=10`（§9.2；範圍由伺服器依可見範圍決定，前端不過濾也不快取，受限使用者搜不到範圍外的主機），輸入停頓 250 ms 才送、以請求序號守門；使用者輸入觸發的查詢，不標 `background`。
- API：`GET api/host-detail/{id}?days=`、`GET api/host-detail/{hostId}/issues?source=&eventId=&days=`、`GET api/host-detail/{hostId}/prtg`、`GET api/host-detail/{hostId}/orders`

### 9.4a `/handlers/{userId}` 處理人員工作頁（本人或具 Assign／ViewAll，資料以檢視者可見範圍過濾）

本人，或具 `Assign`／`ViewAll` 的使用者，點處理人姓名（問題查詢明細／依主機／依問題視角
的處理人欄、詳情頁處理面板、詳情頁案件徽章、交辦單詳情標頭）會連到此頁；其他角色看到的處理人姓名是純文字
（前端 `canViewHandlerPage`），直接輸入網址會看到「只能檢視自己的交辦」（不呼叫摘要與清單 API，後端對他人仍 403）。
側欄直接提供「我的交辦」（`requires: null`，前端依目前登入者導向自己的 `/handlers/{userId}`）——
不新增 Capability；**資料以檢視者的可見範圍過濾**（不是被看者的），與全站查詢頁一致。被查看的使用者已停用時頁面照常顯示，名字後綴「（已停用）」。

- **頁首**：處理人名稱（停用帳號加說明）。
- **摘要**（`GET api/handlers/{userId}/work-orders/summary`，三行，不用 KPI 卡）：
  第一行「今天要處理 N 件，其中逾期 M 件」（逾期大於 0 用警示文字），N＝待我處理件數，與側欄徽章、「待我處理」清單同口徑。
  第二行「今天需要你處理」的可點標籤——今天新增、被退回、觀察到期、3 天內到期（都以件計）；只列大於 0 的，全部為 0 整行不顯示。
  第三行是存量小字：進行中單、觀察期內、上報中、復發、未回覆；復發大於 0 時可點。待我處理＋觀察期內＋上報中＝進行中件數（三者互斥，觀察到期算待我處理）。
  標籤與「復發」就地套用對應的標記篩選（狀態切到「進行中」、網址同步帶 `?status=active&flag=…`，中鍵與新分頁可用），清單上方顯示「只看：…」橫幅與「清除」鈕。
  各數字口徑同儀表板「我的交辦單」卡（非暫停單的進行中成員、不含停用主機）；今天新增、復發、被退回、觀察到期、3 天內到期只在這支摘要端點計算，徽章端點不算。
  「今天新增」＝成員建立日是今天（站台時鐘）；「被退回」＝單最近一筆退回事件之後處理人尚未回覆的成員數；「3 天內到期」＝處理中成員的期限在今天到今天＋3 天（含兩端，已逾期的不算）；
- **口徑說明**（`#handler-caliber-note`）：頁面寫明「這裡的單數與件數不含『問題靜音中而暫停』的單，暫停的單到期後自動恢復；管理者的負載看板只有單數會計入暫停的單」。
- **三個頁籤**：
  - **交辦單**（預設）：一列一張交辦單——單號｜問題（主體，白話說明為次要文字；其下標記「新 N」「退回 N」「觀察到期 N」，0 不顯示）｜嚴重度（含「重大」，推導不到顯示「—」）｜主機（文字依下文「台數口徑」，復發的標「復發 N」，其下是各狀態件數）｜逾期｜未回覆天數｜期限
    （有期限時日期旁一顆鉛筆鈕就地修改，沒有期限時是「設定期限」鈕）｜「回覆」鈕在列尾。來源與最近新增屬佐證，放在展開列頂端的一行次要資訊。
    **窄螢幕（< 576px）**隱藏嚴重度、主機、逾期、未回覆、期限五欄，把這些數字收成「問題」欄底下一行（期限仍可設定或修改；同一張單的兩處期限存檔後一起更新）。
    到交辦單詳情的單號連結只出現一處：可以回覆（看自己的頁）時單號欄也隱藏，連結收進那一行；看別人的頁時單號欄留著，展開箭頭在這一欄。
    自己的頁只留勾選框、問題與「回覆」鈕，手機上一般字級不必橫捲就能看單、回覆；字級「大」以上「回覆」要往右捲，右緣有淡出提示（DESIGN-SYSTEM §8.4a）（送出彈窗在單一台時附「送出並回覆下一張」）。篩選「狀態」（**待我處理**〔預設〕／進行中／上報中／
    有逾期／未回覆／已結案／全部；「待我處理」排除只剩觀察期內或上報中成員的單）與「排序」（**處理優先序**〔預設〕／期限最近／嚴重度／最新建立／成員最多／最久未回覆），勾「只看靜音暫停的單」。
    處理優先序依序比：有被退回的、有逾期的（含觀察到期）、嚴重度高到低、期限近到遠（無期限最後），其餘依建立時間；期限以日曆日計、不扣假日。
    清單與單頭顯示的期限是單的期限；單的期限已過、而進行中成員都帶著更晚的期限時（續掛、觀察中），顯示成員最早的期限，與逾期件數一致。
    「期限最近」「嚴重度」「處理優先序」三個推導鍵對符合篩選的全體排序後才分頁。網址的 `status`、`sort`、`flag` 優先於預設。
    **清單有更新提示**：頁面頂端在側欄徽章的既有輪詢（`lf:badges`，不新增輪詢）發現自己進行中的件數或單數與載入時不同時顯示「清單有更新」與「重新載入」鈕，數字回到原值或頁面自己重載後隱藏（`core/list-update-notice.js`）。
    **空狀態**：「待我處理」是空的、但有觀察期內或上報中的單時，說明它們的台數並提示把篩選改為「進行中」；沒有授權任何主機時寫「尚未被授權任何主機」；
    沒有交辦單、但可見範圍內有未處理問題時寫「你可以看到的主機目前有 N 個未處理問題（影響 M 台）」並附主要按鈕「查看未處理問題」連到問題查詢；
    其餘寫「目前沒有被指派的工作」，說明分「可見主機沒有未處理問題」與「暫時取不到未處理問題的數量」兩種。自己的頁沒有任何進行中的單時，上方摘要與口徑說明不顯示，這段說明排在最前面。
    **點列就地展開**成員（分頁 50、狀態篩選、主機連主機頁、「去處理」連該主機最近掛接日的 §9.3）。
    看**自己**的頁時，每列的「回覆」一律開回覆彈窗（對象預設全部進行中主機；彈窗內可切「只回覆部分主機」，規則見 §9.4b「回覆彈窗」），
    展開的成員表可搜尋主機名、跨頁勾選後回覆選取的主機（`POST api/work-orders/{id}/reply`，`caseIds` 空＝全部進行中成員），
    或勾選多張單一次回覆（`POST api/work-orders/reply-many`）；回覆 modal 為共用元件
    `issue-status-reply.js`，對象文字寫明「全部進行中主機（N 台）」「主機 {名稱}」或「K 張單共 N 台」（台數與件數不同時寫「N 台、M 件」）。
    看別人的頁不顯示回覆——回覆只能回自己的單。
    **暫停的單**（問題目前靜音中）預設不列，清單下方寫「另有 N 張暫停（問題靜音中，到期自動恢復）」。
  - **依主機**：成員平鋪（主機｜問題｜狀態｜涵蓋範圍｜預計完成），列點擊到最近出現日的 §9.3 詳情。
  - **被指派的風險日**：日層級指派（沒有問題維度，不屬於交辦單）。
  這兩項收在頁尾「進階檢視」揭露（`disclosure`），預設收合、記住展開選擇，第一次展開才載入。
- 清單、KPI 都是 SQL 聚合（查詢次數不隨單數或成員數增長）；成員依**檢視者**可見範圍過濾，
  看不到的台數以「另有 N 件因主機不在您的檢視範圍，未列出」交代。
- **被指派的風險日表**：預設只列**推導後未結案**（`DayHandlingDerivation` 推導值，非日層級
  快照——指派後快照恆為 `in_progress` 不會再變，必須看推導）；日期／主機／風險／推導狀態／
  預計完成／逾期，「顯示近 30 天已結案」切換預設關。
- API：`GET api/handlers/{userId}/work-orders?status=&sort=&flag=&paused=&page=&pageSize=`（本人或 `Assign`／`ViewAll`；`status` 另有 `todo`，`sort` 另有 `priority`／`dueSoon`／`severity`，`flag` 為標記篩選，與其他條件取交集，詳見 §9.4b 清單 API 表）、
  `GET api/handlers/{userId}/work-orders/summary`、`GET api/handlers/me/badge`（側欄徽章，單一聚合）、
  `GET api/handlers/{userId}/workload?includeResolvedDays=&casesPage=&daysPage=&pageSize=&unresolvedOnly=&hostName=`（被指派的風險日與依主機頁籤；`hostName` 是「依主機」的主機名搜尋，完全相符、不分大小寫；查無此人回 404）。
  案件與風險日各自伺服器端分頁（每頁預設 20），回 `CasesTotal`／`DaysTotal`；`OpenCaseCount`、`UnresolvedDayCount`、`OverdueCount` 一律以全部項目計算，不受分頁影響。
  `unresolvedOnly=true` 時風險日只列未結案（判定沿用每個日項目的 `isUnresolved`）。
  側欄徽章顯示今天要處理的件數（只剩觀察期內或上報中時不顯示），有逾期時轉警示色，`title` 寫「今天要處理 N 件，其中逾期 M 件；進行中交辦單 K 張、未回覆 J 張」。
  側欄的兩顆徽章（「我的交辦」今天要處理件數、「交辦總覽」未讀回覆單數，後者具 `Assign` 或 `ViewAll` 才有、0 不顯示）
  由 `core/badges.js` 的單一計時器每 60 秒刷新（「交辦總覽」徽章只對具 `Assign` 者顯示與請求——已讀只有 `Assign` 會寫，只具 `ViewAll` 的人看到的數字不會歸零）；分頁隱藏時不打 API，回到前景立即刷新一次；失敗靜默、沿用上次的數字。
  各頁不另開計時器，要跟著更新的頁面訂閱刷新後發出的 `lf:badges` 事件（`detail: { myWork, myWorkOrders, unread }`；`myWork` 是進行中件數，不是徽章上的數字）。

### 9.4b `/work-orders` 交辦總覽與 `/work-orders/{id}` 交辦單詳情（`Assign` 或 `ViewAll`）

**為什麼有交辦單**：案件的粒度是「一台主機的一個問題」，同一個問題落在數百台時，逐台指派、通知、
回覆都不可行。交辦單是案件之上的一層：**一個問題 × 一批主機 × 一位處理人**，
案件成為它的成員。逐日 `IssueHandling` 列仍是唯一投影面，儀表板與報表口徑不變；交辦單**不存自己的狀態**，
狀態由成員推導（`ClosedAt` 只是快取）。資料表見 [DB-SPEC.md](DB-SPEC.md) §A。

**兩條不變式**：(a) 進行中案件必屬一張交辦單——任何建案路徑（交辦、日層級指派、夜間派工）都經
`WorkOrderCoordinator`；(b) 同一處理人同一問題同時最多一張進行中單（部分唯一索引），交辦給已有單的人＝
追加成員、範圍取聯集（全站 ＞ 主機群組聯集 ＞ 指定主機）。

**推導狀態**：進行中＝任一成員未結案；已結案＝成員全部結案（`ClosedReason`：`all_closed`／`moved`／`empty_dispatch`（夜間派工新建卻沒有成員）／
`cancelled`／`admin_closed`）；上報中＝任一成員 `escalated`；暫停＝問題目前靜音中；未回覆＝`LastReplyAt`
為空。同問題在結案後再出現是新案件、新單，不會重開舊的；畫面以讀取時推導標出**復發**（見下「台數、成員表與回覆」）。
結案後唯一的回頭路是處理人當天撤回自己最近一次結案（見下「撤回結案」）。詳情頁逐筆標記讓全部成員結案時，
結案由背景同步服務每輪掃描補上。

**管理者提醒區**（頁籤列上方 `#wo-reminders`；目前靜音中的問題不列入，派不出去的清單由每趟合併，連續兩個日曆日的執行沒再觀察到的項目才移除）：五類——今天新上報的成員、上報超過 N 天沒人處理的成員、最近一趟夜間派工派不出去的問題、上報信沒有任何收件人的單、反覆結案又復發的成員——任一類不是 0 時顯示一則 warning `statusNote`「有項目需要管理者處理」，下方每類一行（`lf-list-row`）寫「N 筆」並附連結：上報逾期連到 `?status=escalated`（進行中頁籤的「上報中」篩選）、派不出去連到 `?section=unassignable#gaps`（待派頁籤並落到派不出去段）、沒有收件人連到第一張單的詳情；今天新上報連到 `?status=escalated`（只在這區顯示、不寄信，與「超過 N 天」分開計數）；反覆結案又復發連到 `?status=active`（復發的成員都在進行中的單裡，單號連結到那張單、成員表標出復發次數）；各類都是 0 或端點失敗時整區不顯示。**具 `Assign` 者另有四類待辦**（`todoIncluded`；只具 `ViewAll` 的 Manager、Dev 這四類恆為 0）：昨晚取數結果（最近一趟取數失敗，與健康頁同一個來源，連到 `/runs`）、可派未派（待派試跑「可以派」的問題數，連到 `?section=dispatchable#gaps`；試跑超過上限時改提示縮小期間）、處理人已停用或暫停接單但名下仍有進行中單（單位是人，明細列每人的單數與台數，連到 `?status=active&handlerInactive=1`）、未分組主機（連到 `/admin/hosts?status=ungrouped`）；同一份資料也是儀表板「需要你處理」列（§9.1）。可派未派依賴使用者可見範圍，只在站內提醒區與儀表板，不進夜間摘要信。**派不出去**在畫面路徑（站內提醒區、儀表板「需要你處理」）是待派試跑第二段「派不出去」的即時問題數（`PendingDispatchCounts.UnassignableIssues`，與同頁待派卡同一份計數、單位是問題）：就地授權後待派試跑已派得出去時畫面立即歸零；沒帶即時計數的路徑（夜間摘要信）仍取最近一趟夜間派工的快照，兩者同一個 `AdminReminderService.Compute`。此時 `unassignableLive` 為 true，畫面寫「派不出去的問題：N 個」，不寫夜間派工與彙整時間、不列明細（明細是夜間快照，與即時數字不一定對得上）；`unassignableLive` 為 false（沒有 Assign 的檢視者、試跑超過上限）時維持「最近一次夜間派工派不出去的問題：N 筆（彙整於…）」與快照明細。資料來自 `GET api/work-orders/admin-reminders`（`Assign`／`ViewAll`，經 `AdminTodoService` 疊上呼叫者的待辦類別），與夜間管理者摘要信由同一個彙整函式 `AdminReminderService.Compute` 算出，不受郵件總開關與提醒間隔影響（郵件關閉時這是唯一管道）；N＝0 時逾期仍以出廠 3 天判定，並常駐 info「提醒信已關閉（設定為 0），此處仍會顯示。」。每類各有預設收合的「看是哪些」明細（`escalated`：單號連結、問題、主機、上報天數；`unassignable`：問題、原因、台數，行尾標 `unassignableAt` 彙整時間；`noRecipient`：單號連結；`newEscalated`：同 `escalated`、`days` 恆為 0；`recurrence`：單號連結、問題、主機、復發次數）；明細每類最多 50 筆，超過時註明總數。

**總覽頁四頁籤**（`bindTabs` 啟用網址 hash，外部可直接連到 `#load`／`#gaps`／`#muted`）：
- **進行中（批次改派與處理人篩選）**：清單可勾選多張進行中的單（表頭全選本頁、跨頁保留勾選）→ 勾選列上「改派給…」→ 選新處理人 → 預覽 → 套用（`work-orders-bulk.js`）。
  預覽 `POST api/work-orders/bulk-reassign/preview`（只讀，`Assign`）每張回分類——`new`（成員連同單換處理人）、`merge`（併入目標處理人同問題的進行中單，原單以「移交」結案；這批裡同問題已有一張先成了目標的單時，後面的也是 `merge`）、`skip`（已是該處理人、已結案、找不到）——
  加上會移動的件數、目標看不到而要以交辦授與補上的主機數（`grantHostCount`）、目標是否暫停接單／沒有 email／沒有處理能力（改派仍可執行，只是提醒）；套用 `POST api/work-orders/bulk-reassign`（`Assign`，`notifyNow` 可選）
  逐張沿用單張改派（`WorkOrderCoordinator.Reassign`），單張失敗不影響其他張，結果逐張回 `ok`／`skipped`／`failed` 與原因；預覽與套用共用同一份分類，預覽數字＝結果。
  一次上限 100 張（去重後超過整批被拒、不做任何事；畫面在勾選超過時停用按鈕並寫「一次最多改派 100 張」），每張仍各發一次通知，改派衝突（處理人正在回覆）沿用單張改派的訊息。
  篩選列另有**處理人篩選**（`handlerId`，網址參數同名；負載看板點人名會切到進行中頁籤並帶入、勾選該人名下進行中的單）。
- **進行中**：交辦單清單——單號｜問題（其下標記：新、復發、退回、觀察到期，0 不顯示）｜嚴重度｜處理人（停用／暫停接單徽章）｜成員（文字依下文「台數口徑」、第二行為狀態彙總、逐日同步中台數與最近新增日）｜
  回覆（有未讀回覆時是「新回覆」淡色徽章，從未回覆寫「N 天未回」，其餘寫最近一次回覆的日期「MM-DD 回覆」、`title` 帶完整日期，已結案的單「—」）｜期限（有逾期成員時另附「逾期 N」）｜狀態（只在狀態篩選為「全部」時出現；其他篩選下靜音暫停、自靜音恢復、續掛停止附在問題下方）。
  來源與建立日只在交辦單詳情頁。篩選：狀態（進行中／上報中／有逾期／未回覆／已結案／全部）、
  排序（最新建立／成員最多／最久未回覆／處理優先序／期限最近／嚴重度；狀態為進行中、上報中、有逾期、未回覆時預設處理優先序，已結案與全部預設最新建立；
  網址 `sort` 優先於預設，使用者自己選過的排序切換狀態時保留）、**群組**（處理人所屬的使用者群組，選項來自 `GET api/work-orders/handler-groups`，派工池群組名後加
  「（派工池）」）；以下三個勾選收在「更多條件」裡（標籤帶已勾選數）：「只看自靜音恢復」（問題靜音在近 7 天內結束的單）、「只看處理人已停用或失去處理能力」（離職或停用後
  逐單改派或代為結案用）、「只看未讀回覆」（`unreadOnly`，SQL 端篩選）。「更多條件」按鈕在篩選列最後，展開的勾選自成一列；處理人下拉最寬 20rem。側欄徽章的未讀數改變時，
  停在「進行中」頁籤的清單依目前篩選與頁碼自動重載。網址參數 `source`／`eventId`／
  `handlerId`／`groupId` 可帶入，帶問題或處理人時上方顯示篩選橫幅與「清除篩選」；另可帶 `status`（指定狀態，例如 `active`）與
  `handlerInactive=1`（預先勾選「只看處理人已停用或失去處理能力」）。成員計數與狀態彙總以頁上
  單號一次 GROUP BY。**停用主機上的進行中成員不計入**這些數字（成員欄左邊的「進行中／總數」、狀態彙總、逾期、「上報中」「有逾期」狀態篩選與成員數排序），
  另在彙總行寫「主機已停用 N」；成員總數不變。狀態欄在續掛已停止時多一枚 warning 徽章「續掛已停止：{原因顯示名稱}」（只在進行中的單）。
- **負載看板**：每位處理人一列（含停用、暫停接單標示）——進行中單｜待處理｜觀察中｜進行中件數｜未回覆單｜逾期件數｜
  近 7 天結案｜最舊進行中，依待處理由多到少排序；「待處理」欄名附 `?` 說明。件＝成員（主機×問題）。待處理、觀察中、進行中與逾期件數取自處理人摘要
  （`IWorkOrderStore.HandlerSummaries`，與本人在「我的交辦」看到的相同，不含暫停單；待處理＋觀察中＋上報中＝進行中）；
  進行中單、未回覆單與近 7 天結案含暫停單，看板上以一句口徑說明寫明。**停用主機上的成員不計入**這些件數。
  派工挑人的負載＝進行中單的進行中成員數（`LoadBoard`，只在 `WorkOrderDispatcher` 一處定義），暫停的單**不扣除**（負載不因靜音瞬間歸零再跳回）。
  每位處理人名稱是連結、每列有「改派此人的單…」：切到進行中頁籤並預先篩該處理人、勾選此人進行中的單（超過一頁時提示用表頭全選本頁或調高每頁筆數），進入上面的批次改派流程。
- **待派三段**（`GET api/work-orders/gaps?from&to&page&section`，`section`＝`dispatchable`／`unassignable`／`notDispatched` 只列該段的問題、各段統計不隨之變，`sectionTotal` 是該段分頁依據；
  同一個問題在不同主機上可落在不同段，各段各算一次）：**可以派**（預設展開；有建議處理人，每列可派台數與「建議處理人（N 台、新建單或併入既有單）」，空時：另外兩段有問題就以一行說明帶過（「期間內沒有可以派的問題；派不出去 N 個、不會派 M 個在下方。」，數字為 0 的段不提，段仍展開），三段都是 0 才顯示「目前沒有可以派的問題」空狀態）、
  **派不出去**（預設展開；沒有可接單人選，依原因分組、每組一次說明：`no_pool` 沒有派工池成員、`all_paused` 派工池成員全部暫停接單、`no_visibility` 派工池成員都看不到這些主機；
  「派工池成員都看不到這些主機」的主機群組去重、每個群組只出現一次並帶台數與問題數，具 `Maintain`〔`canGrantAccess`〕時旁邊有「授權給…」下拉列出啟用中的派工池群組、直接沿用 `PUT api/admin/access/{userGroupId}` 增減式授權，完成後該段重算；
  `no_pool` 的提示下方對具 `Maintain` 者另有「到『群組與授權』設定」連結按鈕；沒有 `Maintain` 時不給連結與授權選單（進不去群組與授權頁），提示改寫「請洽系統管理員…」（`UNASSIGNABLE_HINTS_NO_MAINTAIN`，no_pool 與 no_visibility 兩條不再指到群組與授權）；沒有任何主機群組的主機提示先到「系統管理 > 主機」補群組）、
  **不會派**（預設收合、標題帶總數；閘門排除：嚴重度未達、不再打擾、抑制、已知雜訊、靜音；「不會派的原因」欄名附 `?`，一個原因一行寫到哪裡改）。每段統計 `GapSectionDto` 兩個單位：問題數與（問題×主機）數。
  儀表板待派卡與提醒區的「可派未派」只計前兩段（§9.1）；嚴重度未達的問題不再排在最前面。上限 20,000 的判定不變。
- **待派落點**（`?section=dispatchable|unassignable|notDispatched`，其他值或沒帶當沒有）：進站時切到待派頁籤、三段建好後展開目標段（派不出去另展開「這些問題」並載入清單），等提醒區載入完成（成功或失敗）再捲到段標頭並把焦點移到段標題（`tabindex=-1`）；偏好減少動態效果時直接定位。只在進站那一次、而且頁面開在待派頁籤（`#gaps`）時生效，之後的查詢、派工、授權重載不再強制展開；參數留在網址，在待派頁籤重新整理仍落在同一段，換到別的頁籤再重新整理則不落點。提醒區連結以 Ctrl／⌘／Shift／Alt 或非主鍵點擊時交給瀏覽器另開。待派問題超過上限（三段都不建立）時停在頁籤頂端；目標段為 0 時照樣捲過去、不送清單請求。已在本頁點提醒區帶落點的連結時（網址可能完全相同、瀏覽器不會導覽），由頁面接手：同步網址並切到待派頁籤後落點；清單正在重查時，等新清單到了才落點。
- **單題派工與派工預覽**：「可以派」每列「派這個問題」，頁頭「立即派工」整頁派；兩者都先預覽再確認——`POST api/work-orders/auto-dispatch/preview`（`Assign`，不落盤）與落盤 `POST api/work-orders/auto-dispatch` 共用同一個試跑與分組，
  請求帶 `source`＋`eventId` 時只派該問題（不帶＝整頁）；預覽回將建立與將併入的單數、掛入總件數、每人件數與派不出去的原因，確認框寫「將建立 N 張單、併入 M 張單，共 K 件」（單題時數的是主機，寫「共 K 台」，前綴「問題名稱」）；完成通知的數量用逐人明細加總、單位同確認框。派工（含「沒有需要派的項目」）、批次改派與授權成功後提醒區一併重載。
  沒有任何新成員被派出（多半是別人剛派完）時訊息為「沒有需要派的項目（可能剛由其他人派出）」，不再回「已建立 0 張、併入 5 張，共 0 件」（`nothingToDispatch`，`mergedOrders` 只計真的併入新成員的單）。
  單題派工結果等於整頁試跑中該問題的那幾列，其他問題不受影響。
- **待派（試跑規則）**：期間（預設昨天往前 7 天）內出現、沒有任何進行中案件、且最近出現日還沒被處理人結案的問題，以派工試跑決定——
  SQL 只取候選出現點（排除已有進行中案件），記憶體以與夜間相同的 `WorkOrderDispatcher.Decide`（含 ⓪ 靜音）
  套閘門、可見範圍與選人，依問題分組回：待派台數｜建議處理人｜無法派出（原因 `no_pool`／`no_visibility`
  （列出無人看得到的主機群組）／`all_paused`）｜已排除（閘門計數）。最近出現日已被處理人結案的（主機, 問題）——逐日處理列是結案類、沒有進行中案件，判定走 `OccurrenceStatusResolver` 的處理概況——整筆不進試跑結果：不列在待派頁、不計入儀表板「待派工問題」卡、不登記虛擬單、不計負載，立即派工也不會為它們建案；之後有未結案的新出現日就回到待派。閘門已略過的（例如不再打擾）維持原因，待派頁照常列在「已排除」。夜間派工不套用這項排除。試跑一律視為自動派工開啟、不模擬 ① 與 ③。抑制以「規則可能命中」
  逐主機判定（`KnownIssueCatalog.RuleMayHit`，可能多擋、不會少擋）。候選出現點超過 20000 筆回
  `tooLarge` 要求縮小期間（上限算尚未派出的出現點）；讀逐出現點原始列之前先以聚合的主機數總和減進行中案件數估下界，下界已超過就直接回 `tooLarge`，不必先把整期出現點讀進記憶體。**畫面數字＝按「立即派工」會發生的事**：
  「立即派工」（`Assign`）走同一個試跑再落盤，以設定複本強制開啟自動派工、不改存檔設定；建單依處理人、問題與
  決策來源分組，來源（問題負責人規則／自動派工）與備註比照夜間派工；部分問題失敗時逐組回報、稽核一定寫。
- **不再自動派工**（待派頁籤下方的卡片，**預設收合、展開才載入清單**；標頭 `lf-text-label` 眉標，右側帶「共 N 個問題、M 台」，數字來自輕量計數 `GET api/work-orders/dismissed/count`〔`Assign`／`ViewAll`，與清單同一個查詢〕）：列出被「不再打擾」閘門擋住的（主機, 問題），
  依問題分組（件數多的在前），每組一個標頭列（問題名稱與件數；有 `Assign` 時右側一顆「整個問題恢復」）與一張表——主機｜先前結案狀態（不處理／誤報／已知雜訊徽章）｜
  結案的人｜日期｜「恢復」（有 `Assign` 時）；每頁 50 個問題組，0 筆時顯示「沒有不再自動派工的問題」。待派清單「已排除」欄的「不再打擾 N 台」可點，捲到這一區。
  恢復前以 `confirmAction`（主要色確認鈕）寫出主機（或件數）與問題，成功後 toast 並就地重載這一區。
  **「恢復派工」欄**：每列顯示這件何時會自動恢復——高嚴重度或重大、處理人回覆產生、上線後結案的案件寫「N 天後恢復派工」（`releaseInDays`，第 30 天＝1）；中低嚴重度、管理者代為結案時明確勾選「之後不再自動派工」的寫「永久」（`releaseInDays` 為 null）；
  上線前結案的高嚴重度案件寫「上線前判定」（`preLaunch`，不自動解除，由管理者逐筆或整個問題「恢復」）。判定見下方「不再打擾 30 天解除」。
  資料與判定：`GET api/work-orders/dismissed?page`（`Assign`／`ViewAll`，可見範圍同待派頁）以資料庫端查詢取候選（每個主機×問題鍵最新一件未取消的不處理類案件），再套同一個 `DispatchContext.DismissedCases`
  ——`DismissedKeys` 也是用它取鍵，所以清單與夜間派工、日層級指派是同一份判定，沒有第二份條件（對照測試在固定資料集上逐主機比對兩者結果相同）。「結案的人、日期」不另存欄位：日期取案件結案時間，
  人從處理歷程（同主機、同問題、同狀態、時間最貼近結案時間的一列的操作者）讀，歷程尚待背景同步時退回案件上待寫入的意圖，都沒有顯示「—」。
  恢復端點（能力 `Assign`；不用 `Maintain`，救援帳號沒有業務資料檢視）：`POST api/work-orders/dismissed/restore { hostName, issueKey }`（單筆）、
  `POST api/work-orders/dismissed/restore-issue { source, eventId }`（整個問題，只處理可見主機）；動作只把那件最新案件的 `BlocksRedispatch` 寫成 false
  （不建案、不改狀態與結案時間），目前沒被擋住或看不到該主機回 404；稽核 `work_order_dismiss_restore`，摘要含主機與問題（整個問題含台數）。
  恢復後下一趟夜間派工照常判斷；處理人之後再回不處理是新案件（欄位空值），閘門重新生效。
- **靜音中**（只有 `Maintain` 看得到；沒有該能力時頁籤與面板從 DOM 移除，`#muted` 不生效）：
  目前靜音中的問題，依到期日升冪——問題｜靜音至｜剩餘天數｜起始日｜原因｜設定者｜靜音暫停的交辦單（前 20 個問題
  逐一查張數）｜「延長」「解除」（兩者都開視窗，按鈕帶 `aria-haspopup="dialog"`）。**清單點到該頁籤才載入**（`GET api/admin/issue-owners`）；頁籤標題的數字「靜音中（N）」走輕量計數
  `GET api/admin/issue-owners/muted-count`（`Maintain`），停在其他頁籤時不送清單請求。
- **版面（設計系統 v3）**：每列主體是問題（粗體）；單號、日期、台數用 `lf-text-data`，次要資訊用 `lf-text-meta`；
  篩選欄位標籤用 `lf-text-label`。「問題」「處理人」「成員」欄設最小欄寬（`lf-minw-*`），資料夾帶超長無空白標籤時
  不會被壓成逐字直排，表格在窄螢幕改為左右捲動。無 `Maintain` 的角色沒有「靜音中」頁籤，無 `Assign` 的角色（如主管）沒有「立即派工」。

**詳情頁的處置參考與捷徑**（`/work-orders/{id}`）：單頭可展開「處置參考」（規則的白話說明、影響、可能原因、處置步驟，`guidance`，與風險日問題列同一份組法 `IssueGuidanceDto.From`）與「訊息樣本」（成員中最近一次出現當天的樣本，最多 3 則，`sampleMessages`；最近一天的樣本已隨詳情清除時往前一天找），
展開不離開本頁；多問題單、未命中規則、規則已退役或規則沒有任何知識內容時不放處置參考，訊息樣本不受影響。單頭另有三個捷徑（`issueShortcuts`）：「這個問題的其他交辦單」（具 `Assign` 或 `ViewAll`，連到已篩選該問題的交辦總覽）、
「靜音這個問題」「不再顯示這個問題…」（具 `Maintain`，後者開 §9.2 的三問句面板）、「調整這條規則」（具 `Maintain` 且 `ruleId` 不為 null，連到 `ruleEditUrl`，規則維護頁直接開該規則的編輯）。
沒有權限檢視這張單時成員與處理歷程兩個區塊整個不渲染（連同標題與篩選列），只剩錯誤說明與返回出口。
成員表同一台主機在同頁有多列時，每列標出登錄類型（`LogName`，例如 System、Application；同主機同問題不同登錄類型是不同案件）。

**代為結案的範圍**：`POST {id}/admin-close` 的請求可帶 `caseIds`：不帶或空＝全部進行中成員、整張單結案（既有行為）；帶了則只結案這些案件，其中有已結案或不屬於這張單的整筆拒絕、什麼都不寫；範圍內結案後單上若還有進行中成員，單繼續進行。
畫面「結案範圍」單選：「全部進行中（N 台）」、「只有上報中的（N 件）」（`escalatedCaseIds`，不含停用主機上的成員；有上報成員時才出現且為預設）、「勾選的成員（N 台）」（有勾選才出現）；台與件不同時寫「N 台、M 件」，只知道件數時寫「N 件」；選全部時另提示含已停用主機上的 N 件。

**不再打擾 30 天解除**（唯一判定 `DismissalRelease`，`DispatchContext.DismissedCases`、資料保留清除、不再自動派工清單與新案件標記都呼叫它，不得另寫第二份天數或條件）：一件會被擋的案件，同時符合下列全部時對閘門解除一次——
①`BlocksRedispatch` 為 null（處理人回覆不處理類產生；管理者代為結案明確勾選「之後不再自動派工」的 true 是永久）；②該問題**目前規則**的嚴重度為高或帶重大旗標（規則可在畫面調整，不用靜態表；規則不存在或 Linux 事件編號 0 無法唯一對到規則時視為非高、不解除）；
③結案日不早於生效日 `DismissalRelease.EffectiveFrom`（2026-11-25，程式常數；上線前結案的不自動解除，清單標「上線前判定」）；④以日曆日差計，判定日距結案日超過 30 天（第 30 天仍擋、第 31 天不擋）。
中、低嚴重度維持永久；30 天不是設定。解除後問題仍在發生，夜間派工與立即派工照常建單，新案件帶「先前判定不處理（日期、判定人），已滿 30 天仍在發生」標記（成員 `priorDismissal`、單頭 `priorDismissalHosts`，讀取時推導不存欄位，判定人取前案處理人帳號），
放行時在單歷程寫一筆系統事件 `dismissal_released`（趟末每張單合併一筆，帶件數）；處理人再次回不處理就重新計 30 天。回覆彈窗、代為結案說明與結案通知信對高嚴重度的問題改寫「30 天內不再派工，之後仍在發生會重新派工」（伺服器的 `dismissalReleases` 布林決定）。

**問題名稱單一出口**：全站問題名稱只有一個產生點 `IssueNames`（Core）：Windows 事件「來源 EventId N」；事件編號為 0（Linux、PRTG）只顯示來源，並在恰好一條規則命中時附規則名稱，不顯示「0」；PRTG 固定短稱。
`LogIssueSignature.SourceEventLabel` 的 Windows 分支委派它；待派頁、管理員提醒、不再自動派工清單、立即派工與人工交辦建立的單、夜間派工、通知信、問題查詢一律走它（DTO 的 `IssueLabel`／`DisplayLabel`），前端不自行組「來源 (編號)」。
已存進交辦單與歷程的名稱不回寫，顯示時以單上的來源與事件重新產生，取不到才用存的字串。

**停用主機不計入台數**：處理人徽章（`GET api/handlers/me/badge`）、處理人摘要、負載看板、交辦總覽的成員數與儀表板「我的交辦單」卡（同徽章資料）、
候選人清單的負載與夜間派工的負載，一律以 `WorkOrderQueries.DisabledHostKeys`（已停用主機的 `host_name_key`，同名鍵仍有啟用主機者不算）排除，
排除只作用在進行中成員的件數與逾期數；單本身仍是進行中的單，單數不扣。主機重新啟用後下一次讀取即恢復計入（不存欄位）。
報表與儀表板其他卡不計交辦單成員台數，沒有同型口徑。

**詳情頁 `/work-orders/{id}`**：頁首卡（`lf-entity-head`）——單號與問題為主標，狀態（進行中／暫停／已結案）、來源、自動續掛徽章同一列，
管理動作（回覆這張單、改派、退回處理人、取消交辦、代為結案）在卡片右側，開 modal 的動作帶 `aria-haspopup`；
白話說明與交辦說明為內文，處理人、成員彙總（含「逐日同步中 N 件」）、期限、最近回覆收成一行 `metaLine`；
該行在有值時多兩個事實：「主機已停用 N 件（不計入處理人的件數）」（`counts.activeOnDisabledHosts`）與「處理人目前看不到 N 件」
（`handlerUnseenMemberCount`：進行中、不在停用主機上的成員裡，不在處理人可見主機內的件數；讀取時以 `IVisibilityService.GetVisibleHostIdsFor(處理人)` 計算、不存欄位，
規則同夜間派工的可見主機、不含案件授與；已結案單恆為 0；0 時不顯示）；續掛已停止時 `metaLine` 下方多一則 `statusNote('info')「續掛已停止：{原因顯示名稱}…」`；
範圍與續掛開關、建立、最近新增屬佐證，收在「詳細資訊」揭露內；成員表（主機欄：停用主機上的進行中成員加 `lf-badge--neutral`「主機已停用」，`WorkOrderMemberDto.HostDisabled`；附註欄顯示處理人回覆時寫的說明，狀態為上報中時標籤為「上報原因」，`WorkOrderMemberDto.Note`；逾期是風險狀態，用警示文字；PRTG 建案證據預設收合，點揭露鈕展開）（分頁 50、狀態篩選、「複製 CSV」逐頁取回全部成員）；**窄螢幕（< 576px）**成員表只留勾選框與主機欄，狀態、期限（含逾期）與附註欄的內容（含關聯單連結與佐證揭露）接在主機名稱下方，期間不顯示，手機上不必橫捲；
時間軸（交辦單事件：建立、追加、併入、改派、拆出／拆入、回覆、退回、取消、代為結案、結案；狀態碼與處理人 id
在前端轉成中文與人名；新到舊先列最近 10 筆，「顯示更早的 N 筆」展開全部，列印時全部印出）；管理動作：**改派**（整張單換人，目標已有同問題單時併入、原單 `moved`）、
**拆出主機**（勾選成員給另一人）、**取消交辦**（原因必填：成員案件關閉，案件寫出的非結案日子改回明確未處理並
記 `issue_status_cleared` 歷程，使用者自己標的日子不動）、**代為結案**（`Assign`＋`Handle`，結案四態＋原因必填，請求另帶 `BlockRedispatch`：
結案為不處理類時代表「這台主機的這個問題之後不再自動派工」，預設 false，結案為已處理時忽略；逐案走同一套同步。對話框打開時不預選結案狀態，未選狀態或原因未填時確認鈕停用；選不處理類才出現「這台主機（多台時「這 N 台主機」）的這個問題之後不再自動派工」勾選框（預設不勾，改選已處理時隱藏並清掉）；後果說明固定告知處理人會收到結案通知，不處理類另以 warning 提示說明不勾時問題再出現會重新派工、不想再收到可勾選或改用靜音；確認鈕寫出動作與台數「代為結案 N 台」）、**退回處理人**（`Assign`；單上有 `escalated` 成員時才顯示，說明必填 ≤500：這些成員改回
`in_progress`、逐日歷程沿用同一套同步，記事件 `returned`、稽核 `work_order_return`，通知處理人；不推進 `LastReplyAt`，
所以退回不會讓單變成「新回覆」）。

**撤回結案**：處理人按錯結案時，當天可以在單頁把自己**最近一次結案的那一批**改回處理中。那一批＝目前處理人名下、結案時間相同且最晚的成員
（一次回覆以同一個時間寫全部成員），取消的、改派前由前一位處理人結案的、管理員代為結案的（以單上 `admin_closed` 事件時間辨認）都不算；單還在進行、只有部分成員結案時也能撤回。
判定只有一份（Core `WorkOrderUndoClosePlan`），單頁預覽與動作（鎖內重算）共用。「當天」是站台本地日曆日。擋下並說明原因的情形：
不是處理人本人；過了結案當天；整張單由管理員代為結案或取消，或今天的結案都不是本人做的；主機已移到別張單；單上還有成員在逐日同步；
同主機同問題已有進行中或較晚建立的案件；單已結案且同處理人同問題另有進行中的單。靜音代為結案走代為結案，不能撤回；觀察期滿一鍵結案與詳情頁逐筆標記都是本人的結案，可以撤回；沒有由 AI 或系統自動替成員結案的路徑（結案掃描只結單）。
- 寫入（`WorkOrderCoordinator.UndoClose`）：單清掉結案時間與原因；成員改 `in_progress`、清空說明與停派旗標（「不再打擾」不再成立），期限依這一批的最高嚴重度自撤回日起算（`DefaultDueDays`：高 3 天、中 7 天；低或推導不到不設）。
  單重開時期限一併換成新期限；沒有新期限時保留還沒過的原期限。單沒有結案時不動單的期限。
- 逐日列走 `CaseDayModes.UndoClose`：改回本案件在那一次結案寫下的結案列（案件編號相同且更新時間等於結案時間），並接上還沒有結論的日子；其他已有結論的日子（更早的、結案後手動改的）不動。日層級狀態由逐日列推導，跟著回到處理中。
  超過 5000 列時改由背景展開，展開完之前又有新的回覆、取消或改派時，先寫完撤回再套用新動作。
- 請求帶畫面上那一批的結案時間（`closedAt`），與伺服器目前的那一批不同就擋下，連按兩下或另一個分頁不會撤到沒看過的一批。
- 該次結案若是在風險日詳情標「已知雜訊」，那一次寫下的雜訊記憶一併刪除（同帳號、同時間的才刪）。
- 單歷程記 `close_undone`（原結論、件數、新期限），逐日歷程記 `case_close_undone`，稽核 `work_order_undo_close`；不寄信。
- 畫面：詳情 DTO 的 `undoClose` 只給處理人本人（具 `Handle`）——能撤回時帶件數、結論、新期限，單頁出現「撤回結案」（單已結案時是唯一的動作鈕），確認框寫明件數、原結論與新期限；今天有結案但被擋時只帶原因，頁首以 info `statusNote` 顯示；其餘為 null，什麼都不顯示。

**手動改到已結案交辦單的某一天**：在風險日詳情（單筆或批次）標記的那一天屬於已結案、非取消的成員，而該（主機, 問題）沒有進行中案件、改成的狀態（含清除）也和結案狀態不同時，
只有那一天會變、單仍是結案。回應的 `closedWorkOrders` 帶出單號、整張單是否已結案、結案狀態、呼叫者現在能否撤回；看不到那張單的人不帶（判定 `CanViewWorkOrder`，與單頁授權同一份）。
成功訊息接著寫「只改了這一天；交辦單 #N 仍為「誤報」結案，不會有人繼續追」並連到單：能撤回時指向單上的「撤回結案」，否則寫「需要繼續處理，請管理員重新交辦」（`core/closed-order-notice.js`）。
同一天再改一次時該列已不屬於那個成員，不再提示；統一標記不會改到已有結論的日子，所以沒有這個提示。

被改派走的原處理人可唯讀開啟原單（`lf_work_orders.previous_handler_id`，只記最近一位；整張改派時記在被改派的單，
併入既有單時記在原單；拆出不記），標頭下方提示「此單已移交給 {目前處理人}，你只能檢視」且不顯示動作鈕。
回覆鈕依詳情 DTO 的 `ViewerCanReply`（本人、具 `Handle`、單未結案，後端單點決定）。
處理人回覆不能選「未處理」（`IssueStatusValidation.ValidateReply` 擋下，要退回由管理者處理；詳情頁逐筆標記的「調回未處理」不受影響）。
回覆 modal（共用元件 `issue-status-reply.js`，我的交辦、處理人工作頁、問題查詢的依問題視角都走它）選到不處理、誤報、已知雜訊時，在狀態下方顯示 warning 說明「這台主機的這個問題之後不會再派給任何人；需要恢復請找管理者。」，選其他狀態時不出現（三態判定為 `core/handling-statuses.js` 的 `isNoFixClosure`）。
回覆與交辦 modal 的預計完成日在 `change`／`blur` 即時檢查「不可早於今天」，送出前有錯誤則 focus 到第一個錯誤欄位。
預計完成日上限為今天起 90 天（`core/handling-statuses.js` 的 `MAX_DUE_DATE_DAYS`，與後端 `WorkOrderReplyService.MaxDueDateDays` 同值）：
回覆 modal 與處理人工作頁（§9.4a）的期限編輯器都以它設 date input 的 `max`，回覆 modal 手打超過時送出前擋下並提示「預計完成日最多只能設在 90 天內」。
交辦建單成功的 toast 帶單號連結（1 張「查看單號 #N」；多張列前 3 張，其餘寫「等 N 張」連到第一張）。
上報信（無法處理）在單一交辦單轉入 `escalated` 時多一行「交辦單：單號 N」。
取消交辦的確認文字依 `GET api/settings/display` 的 `mailWorkOrdersEnabled`（`MailEnabled` 且 `MailNotifyWorkOrders`）切換：
開啟時「處理人會在下一封交辦摘要收到取消通知」，關閉時「目前未啟用交辦通知，請自行告知處理人」。

**台數、成員表與回覆**（下列欄位皆讀取時推導、不存欄位）：
- **台數口徑**：單頭、我的交辦與交辦總覽的「台」是不重複主機數，「件」是成員（主機×問題）數；文字由 `format.js` 的 `hostCountText` 組成「進行中 N 台」；累計台數或件數任一個和 N 不同時，接「；累計 M 台、K 件」。
  詳情與清單列在既有的 `counts` 之外另帶 `activeHosts`、`replyableHosts`（回覆整張單涵蓋的主機，含停用主機）、`totalHosts`、`recurrenceHosts`、`observingHosts`、`observationExpiredHosts`、`todoHosts`、`newTodayHosts`、`returnedMembers`、`severity`、`critical`（停用主機上的成員不計入各主機數；`counts` 的語意不變）。
  處理人摘要（`HandlerSummaryDto`）的 `todoCases`、`observingCases`、`escalatedCases`、`newTodayCases`、`recurrenceCases`、`observationExpiredCases` 都是件數。
  回覆對象、送出鈕與成功訊息以 `format.js` 的 `scopeCountText` 寫台與件：兩者相同只寫「N 台」，不同寫「40 台、200 件」。台數跨單去重，由 `POST api/work-orders/reply-scope` 或回覆回應的 `hosts` 提供。
  單頭的成員行寫「其中 N 台是復發」；嚴重度取單內進行中成員最近一次出現的最高嚴重度，沒有進行中成員時取最後已知值，推導不到顯示「—」。
- **復發**（唯一判定 `IssueRecurrence`，與派工延續性偏好共用 `DispatchContext.ContinuityDays`）：同主機同問題的上一件案件以「已處理」結案，且結案日距本件建立不超過 30 天（日曆日差，第 30 天算、第 31 天不算）。
  不處理類結案、已取消的案件、沒有上一件都不算。成員帶 `isRecurrence`、`recurrenceCount`、`lastReply`、`occurrence`。
- **成員表**一件案件一列：狀態格在復發的成員附「復發 N 次」與上一件的回覆（日期、狀態、說明，過長截斷、全文在 tooltip），觀察中的成員附「觀察期間再發生 K 天」「沒有再發生」或「觀察期間沒有收到紀錄，無法判斷是否再發生」
  （K＝觀察開始日〔不含〕到今天、該主機該問題有出現紀錄的日數；沒有任何分析紀錄不等於沒有再發生）。狀態篩選為「全部」時依主機、再依日期由新到舊排，同主機的舊案件標「第 N 次」。
  成員表有主機名搜尋（`GET {id}/members?hostName=` 可重複多次，完全相符、不分大小寫，最多 500 個，超過回驗證錯誤；與檢視者可見範圍取交集，帶主機名篩選時 `hiddenMemberCount` 一律為 0，避免探測不可見主機）與「已選 N 台」，勾選跨頁保留；
  整單結案後成員篩選自動切到「全部」，空狀態依篩選與成員總數組字。
- **回覆彈窗**（共用元件 `issue-status-reply.js`；清單列「回覆」、交辦單頁「回覆這張單」、依問題視角同一個入口）：對象預設「全部進行中主機（N 台）」，送出時 `caseIds` 為空；0 台不開窗並提示「這張單已沒有進行中的主機」。
  彈窗內「只回覆部分主機」切到就地面板（不另開 modal）：搜尋或貼上多個主機名（換行、逗號、空白分隔）自動勾選命中的，找不到的名稱列在面板內（「找不到 N 個進行中的主機：…」），勾選跨頁保留並顯示已選台數；貼上清單前端每 40 名一批查詢。
  在搜尋框貼上（`paste`）切出兩個以上名稱時，自動執行與「篩選／勾選」鈕、Enter 同一個查詢與勾選；只貼一個名稱不自動篩選。
  「這次的結論」是一排單選按鈕、**不預選**，未選時送出鈕停用並提示「請選擇這次的結論」；選「處理中」時送出鈕寫「更新為處理中（不結案）」、選結案類結論時寫「結案 N 台」（件數與台數不同時寫「結案 40 台、200 件」；主機詳情「這台的交辦」以問題計寫「結案 N 個問題」；其餘一起結案時是兩部分合計）；選「觀察中」提供 3／7／14 日快捷、預設 7 日。
  提示行「請選擇這次的結論」放在頁尾、按鈕上方固定一行高的槽（`lf-hint-slot`）裡：視窗矮時只有內容區捲動，提示一直看得到；選了結論提示收起後槽仍佔一行，底部按鈕不位移（整單、部分、其餘三種模式皆然）。
  進到「其餘」那一步時焦點放在結論鈕上（帶回失敗的內容時是已選的那顆，否則第一顆），剛按的送出鈕已停用、留不住焦點。
  「其餘 N 台」有兩種走法，`caseIds` 為空＝全部進行中（回覆端點沒有新欄位）：
  1. 同表單設定：只回覆部分主機、選了結案類結論、`followUp` 存在且面板已取得進行中總台數時，結論下方多一段「其餘 N 台一起設為…（選填）」（N＝進行中總台數－已勾選台數，0 台不出現）；
     可選的結論與第二步相同，不預選、可再點一次取消，選了觀察中帶 3／7／14 日快捷與預設 7 日，處理中帶日期欄。說明欄沿用同一份處理說明，需說明的結論（不處理、無法處理）也靠這一份。
     送出依序呼叫 `submit`（勾選的）與 `followUp.submitRest`（其餘），兩次的最後參數是 `{ batch: true }`，呼叫端不出成功訊息，由彈窗出合併的一則（「已回覆 2 台為已處理；3 台改為觀察中，至 12-01」）。
     第二次失敗時彈窗不關，勾選的那部分已更新畫面並出它自己的成功訊息，彈窗切到下一種走法並保留其餘的結論、日期與說明，顯示錯誤。
     其餘選到不處理類（`isNoFixClosure`）時，其餘區多一行與主結論同款的後果說明（`noFixConsequenceText`；其餘 2 台以上用複數、`dismissalReleases` 沿用呼叫端），取消選擇或其餘區收起時一起隱藏。
  2. 沒選其餘結論：勾選的送出成功、單內仍有進行中主機時，彈窗留著並問「其餘 N 台要一起設為…」（結論重選、說明清空）；「送出並回覆下一張」不進這一步，改在成功後提示「其餘 N 台尚未處理，這張單之後還會再出現」，並以 `onApplied({ restRemaining })` 通知呼叫端不要把這張單記為已處理。
  「下一張」的尋找順序（`handler-detail.js` `openNextOrder`）：本頁後面 → 就地更新後補進本頁的 → 後面各頁 → 第 1 頁起到原本那頁，每頁最多讀一次；
  已結案、這次回覆過與勾選中的單不算候選。沒有候選但仍有勾選的單時提示「其餘 N 張已勾選，請用批次回覆」。尋找途中改篩選或換頁即作廢。
  主機面板（`reply-host-picker.js`）窄螢幕（< 576px）把狀態欄接在主機名稱下方。
  主機面板載入失敗（`load` 帶 `silent`，沒有 toast）時在面板內常駐一行「主機清單載入失敗，請再試一次。」（`#wo-reply-pick-error`，`role=alert`），下一次成功載入清掉；
  送出被拒（400／403）時呼叫 `picker.refresh()`：重載目前頁（貼上清單則就地剔除），並以已勾選主機名分批查詢（與貼上清單同一條 `lookupAll`）確認仍進行中，不在其中的勾選移除（含不在目前頁的）、同步更新進行中總台數；查詢失敗保留勾選並顯示面板提示。
  第一次回的是非結案類不出現其餘區也不續問。
  回覆對象含復發主機時，頂端提示「其中 N 台是反覆發生的問題」（主機詳情「這台的交辦」以問題計：「其中 N 個問題是反覆發生的」，`recurrence.unit = 'issue'`；一次回覆多張單以件計，`'case'`）並排出三個建議鈕：「還在處理（設預計完成日）」、「觀察 7 日」、「請管理員評估調整規則或靜音」
  （後者等於選「無法處理」並在說明欄預填「重複發生，請評估調整規則或靜音」，已有說明不覆蓋）；選「已處理」不擋。
  鍵盤：結論按鈕群組以方向鍵切換，說明欄 Ctrl／⌘＋Enter 送出，Esc 關閉並保留草稿（輸入過內容時先問要不要放棄，見 DESIGN-SYSTEM §6b）。成功訊息寫出單號（一次回覆多張單的除外）與結論（「#17：已回覆 N 台為已處理」「N 台改為觀察中，至 12-01」「N 台目前為處理中，說明已更新」「N 台已上報管理者」），三個呼叫端共用 `replyOutcomeText`。
  被拒（單已改派 403、已結案或成員已非進行中 400）時訊息常駐到使用者關閉為止，403 寫出新處理人（「這張單剛改派給 {處理人}，你的說明仍保留在草稿」），被拒一律可複製說明（批次被拒後取消勾選會換一份草稿），並自動重新載入單頭、成員表、清單與 KPI。
- **回覆保留期限**：回覆「處理中」而未填預計完成日時，只有「目前就是處理中」的成員保留原有期限（回覆與 `IssueCaseCoordinator.SyncStatus` 同一條規則）；填了以新日期為準；
  目前是觀察中的成員，期限欄存的是「觀察至」，不當期限帶回處理中；回覆「觀察中」時期限欄存「觀察至」。
- **預設期限**：夜間派工新建的單、案件與逐日列，依該問題嚴重度自建立日（站台時鐘）起算——高 3 天、中 7 天、低不帶（常數 `DefaultDueDays`，不是設定）；夜間續掛進既有單的成員：單的期限還沒過（不早於續掛當天）就沿用單的期限；單沒有期限（先前建的）或期限已早於續掛當天，改依該成員嚴重度自續掛當天起算預設期限（`DefaultDueDays.MemberDueDate`，今天走注入時鐘），新成員不出生即逾期，舊成員不回填。立即派工（`WorkOrderBoardService.RunAutoDispatch`）新建的單同樣依該組成員的最高嚴重度帶預設期限；併入既有單時沿用單的期限。
  既有案件不回填，所以既有的單與成員仍沒有期限、不會因此出現在逾期。人工交辦以同一組常數預填（§9.2）。
- **觀察到期一鍵結案**：單頭有「把到期且沒有再發生的 N 件結案」鈕（`observationExpiredQuietCaseIds`：觀察到期且 K＝0 的進行中成員；沒有分析紀錄與有再發生的不列；只有 `ViewerCanReply` 且單進行中才顯示）。
  點選先確認，再以既有回覆端點送「已處理」、說明「觀察期滿未再發生」；不自動結案。
- **清單有更新提示**：交辦單頁與我的交辦共用（§9.4a），數字取自徽章輪詢的進行中件數與單數。
- **上報後的通知交代**：回覆為「無法處理（上報）」的結果帶 `escalationNotifiedAdmins`（有 email 且會收到上報信的管理員數，郵件停用為 0；沒有新上報為 null）：toast 寫「已通知 N 位管理員」，0 時寫「目前沒有可通知的管理員，已列入交辦總覽提醒」。

**未讀回覆**：處理人回覆後管理者要能一眼看出。`lf_work_orders.admin_seen_at` 記具 `Assign` 的使用者最近開啟詳情的時間
（不做逐人已讀）；**未讀＝進行中、有回覆，且 `last_reply_at` 晚於 `COALESCE(admin_seen_at, created_at)`**。
判定只有一份定義：C# 端 `WorkOrder.HasUnreadReply`，SQL 端 `EfWorkOrderStore.UnreadReplyPredicate`（清單 `unreadOnly` 篩選與
未讀計數共用），兩處互相註明。詳情的 GET 不寫任何東西；前端載入詳情成功後呼叫一次 `POST {id}/seen`（靜默），
後端只在檢視者具 `Assign` 時寫入 `admin_seen_at`（單句 UPDATE，不動 `updated_at`），其餘一律回 200（`ApiResponse<bool>`）不寫入——
唯讀的 `ViewAll` 與處理人本人開詳情不算已讀。處理人再次回覆就又變成未讀。

**逐日同步**：改案件狀態的操作（建單、回覆、取消、代為結案、改派）先改案件列，再估算逐日寫入量——
不超過 5000 列就地展開（回應 `synced=true`），超過就標 `DaySyncPending` 交背景 `CaseDaySyncHostedService`
分批完成（回應帶待同步案件數）。同步函式冪等：同一次意圖重跑不重複寫；待同步期間再操作同一案件時新意圖覆蓋舊意圖。
進度出現在詳情頁「逐日同步中 N 件」與活動告示「交辦逐日同步：同步中 N 件」（`/api/run-activity` 的
`caseDaySyncPending`，與 `isRunning`／`isFetchRun` 無關）。背景服務每 5 秒一拍，閒置時退避至 30 秒（5／10／20／30 秒，`CaseDaySyncSchedule`），資料版本一變動即喚醒。

**夜間掛接**（每個主機日寫入後；①②③ 在 `IssueCaseCoordinator.AttachNewDay`，剩下沒人接的問題交給 `NightlyDispatch`，由 `WorkOrderDispatcher.Decide` 判定 ⓪、閘門與 ④⑤⑥；本機、NetIQ、PRTG 三路並行共用一份
派工脈絡，決策與寫入整段在脈絡鎖內）：
⓪ 問題目前靜音中，或紀錄日落在靜音區間 → 不派新工（與讀取側單一列判定同一條規則；②③ 照常，
靜音日本來就視同已有結論）；
① 當天已有標記或既有處理 → 略過；② 有進行中案件 → 掛入；③ `AutoApply` 機房結論 → 套用（§7.1）；
**派工閘門**不過 → 略過並計數（已抑制、已知雜訊、嚴重度不列入未處理計算、不再打擾）；
④ 續掛：同問題有進行中且範圍涵蓋此主機、開啟續掛、**處理人符合派工資格**的單 → 掛入（多張時取處理人負載最輕者，同分取建立最晚者——
群組分攤會產生同問題多張可續掛單）；資格不符的單不續掛，決策往下走 ⑤⑥（見下「派工資格」）；⑤ 問題負責人（§7.1）；
⑥ 自動派工（系統設定開啟時）：候選＝啟用∧未暫停接單∧派工池群組成員∧具 `Handle`∧看得到此主機；
選人順序：本趟已為此問題選中且看得到此主機者 → 最近 30 天內此主機此問題最後一張 `resolved` 單的處理人
（延續性偏好）→ 負載最輕（同分比單數、再比帳號）；無候選 → 計入待派。
同一主機同一感測器已有進行中的 PRTG Warning 交辦時，同感測器的趨勢 finding 在通過 ⓪ 與閘門後改計
`related_warning_active` 略過（同批的 Warning 先派），處理人手上那張 Warning 單已足以行動；
寫成員時在鎖內重查該主機的進行中案件，決策之後才由 Web 路徑建出的（主機,問題）不再重複建案、計
`open_case_exists` 略過，本趟新建卻因此沒有任何成員的單，收尾時以結案推導收掉、不列入摘要與通知。
**派工資格**（唯一判定 `WorkOrderDispatcher.IneligibleReason`，④⑤⑥ 共用）：基本資格＝在候選人快照內（啟用且具處理能力）∧未暫停接單，三條路徑都要；
「看得到這台主機」只有續掛與自動派工要求，問題負責人不要（管理者明確指定的負責人，系統不替他判斷看不看得到）；自動派工另要求在派工池。
派工用的可見主機由 Web 的 `DispatchCandidateSource` 每趟算好交給 Core：群組授權、主機負責人、問題負責人所到之處，**不含案件授與**
（案件授與只讓處理人打開自己的處理紀錄）；未暫停且「在派工池或有進行中可續掛單」者才計算（有可續掛單的人即使不在池內，看得到的新主機也照常續掛）。
**續掛已停止**：④ 因處理人不符資格（`handler_inactive` 已停用或失去處理能力、`handler_paused` 暫停接單、`host_not_visible` 看不到新主機）擋下的單，
趟末寫入 `lf_work_orders.continuation_stopped_reason`／`continuation_stopped_at`（單句 UPDATE）；同單被擋與成功並存時以被擋為準。
該趟成功續掛且沒被擋的單清除標示；處理人已恢復基本資格而本趟沒被擋的單，原因為 `handler_inactive`／`handler_paused` 者一併清除
（`host_not_visible` 等下一次成功續掛才清）。被擋期間已派給別人的不追回；都沒人接的進待派並帶無候選人原因。
`GET api/work-orders`（列）與 `GET api/work-orders/{id}`（詳情）回 `continuationStopped`、`continuationStoppedReason`、`continuationStoppedLabel`、`continuationStoppedAt`（僅進行中的單）。
管理者建單時明確指定處理人與主機不受資格限制（看不到的主機只提示、不擋）。
④⑤⑥ 只寫當日一列、不回溯歷史。夜間建的單一律指定主機、不續掛（自動派工的處理人不一定看得到全部主機）；
同問題新主機由「該人已有此問題進行中單 → 掛入」接上。夜間留痕寫交辦單事件（建單 `created`、趟末每張有新增的單一筆
`appended`），執行紀錄一行摘要（`NightlyDispatch.DescribeSummary`：建單數、掛入件數、無候選人件數、靜音略過、閘門略過與四項明細，
另有途中結案、已有進行中案件、途中改派、同感測器 Warning 等略過時各帶一句）；自動派工開著但派工池沒有可接單的成員時，每趟另記一則警告。派工脈絡建立失敗時整趟
略過派工並計為 `unavailable`，不讓分析失敗。

**靜音**（問題負責與靜音 `IssueProfile.Mutes`，區間清單為唯一事實來源）：
- 設定 `PUT api/admin/issue-owners/{source}/{eventId}/mute { days（1～365）| until, reason（必填，≤500）,
  existingOrders: pause|close }`，到期日＝今天＋days−1；今天已在靜音中再設定＝重設迄日（可縮短），不新增區間。
  `DELETE …/mute` 提前解除：迄日改成昨天（起日為今天則刪除區間）。皆 `Maintain`；`existingOrders=close`
  另需 `Assign`＋`Handle`，把該問題進行中的交辦單以「不處理」代為結案（案件 `BlocksRedispatch` 寫 false，不擋靜音解除後的派工），能力不足整筆 403 零寫入。
  稽核 `issue_mute`／`issue_unmute`；原本就在靜音中時，`issue_mute` 依新迄日寫「延長」「縮短」或「期限不變」並帶舊迄日（`PreviousTo`）。
- **單一列判定**：某一列（問題, 紀錄日）靜音＝問題目前靜音中，或紀錄日落在它任一區間。清單、卡片、排行、
  待辦、逾期、派工全用這一條；記憶體只有 `IssueExclusion.IsMuted` 一份（派工脈絡 `DispatchContext.IsMuted` 委派它），
  SQL 為 `IssueExclusionSql`，兩者以同口徑測試守住。
  效果：靜音中整個問題消失（含靜音前的日子）；到期後區間內的日子仍視同已有結論、區間前的未處理日子回到待辦；
  提前解除從解除當天起恢復。一天只剩靜音問題時日狀態推導為已處理（`DayStatusRule.Resolve`）。
- `IIssueAggregateQuery` 每個方法第一個參數都是 `IssueExclusion`、**沒有預設值**（反射守門）：呼叫端必須明寫
  `IssueExclusion.None` 或帶靜音；授權、校準、規則命中統計、問題負責與靜音選擇器、詳情頁基準一律 `None`。
  SQL 只帶與查詢期間重疊的區間（`IssueExclusion.ForRange`）。日風險主機數來自分析當下的風險等級，
  靜音前被該問題拉高的日風險維持原值（與抑制同一取捨）。
- 快取：`IssueExclusion.CacheToken`（今天＋全部區間）併入儀表板、排行、待辦快照的快取鍵，換日到期也失效。
- 分析側：紀錄日落在區間的問題標 `Suppressed`（不拉日風險、不進 AI 敘事、不觸發負責人通知），以合成的抑制項目
  `IssueMute` 呈現、只包在分析側入口；規則頁的抑制清單看不到它。
- 交辦單：問題目前靜音中的單推導為暫停。處理人清單與徽章預設排除，總覽預設列出並標「暫停」與靜音至；
  解除或到期後以「只看自靜音恢復」找得到（當天設定當天解除的例外：區間整段刪除，不留恢復紀錄）。靜音 modal 顯示該問題進行中的單數與件數，二選一「暫停，到期自動恢復」
  （預設）或「代為結案為不處理」。代為結案逐張寫入與稽核；中途失敗時回傳已完成、失敗及未處理單號，
  畫面保留輸入並要求先核對失敗單（該單可能已部分更新），再決定是否重試。
- 入口：依問題視角「靜音」、交辦單頁「靜音這個問題」、問題負責與靜音頁（靜音／延長／解除）、總覽「靜音中」頁籤（延長／解除）。
  modal 三句常駐提示：新資料不進待辦與告警、到期自動恢復；靜音前未處理的日子到期後會回來，永久結案用統一標記；
  只想對某些主機或群組噤聲用抑制。
- **視窗先說目前是否已靜音**（`pages/issue-mute-modal.js`）：已靜音時標題與按鈕是「延長靜音」，並寫「目前靜音至 {日期}｜原因：{原因}｜設定者：{帳號}」；
  選的迄日比目前早時，期間說明加「，比目前的靜音短」（同一天不算）——送出是重設迄日，預設的 1 週會把剩一個月的靜音縮短。
  呼叫端知道目前區間就傳 `currentMute`、確定沒有就傳 `null`；不知道的（依問題視角、交辦單頁）不傳，由視窗查 `GET api/admin/issue-owners`。
  查不到照常開窗，並警示「無法確認目前是否已靜音；若已靜音，送出後會以這次的期間取代。」
- **「不再顯示這個問題…」面板同樣先說**（`pages/hide-triage-panel.js`，查詢、日期換算與警示和靜音視窗同一份）：只在「暫時」加「全站」顯示「目前已靜音到 {日期}」；
  選的天數比目前短時接著寫「套用後會提早到 {日期} 結束」，改天數跟著更新。查不到時顯示同一句警示，不當成沒有靜音。這一塊不掛 `role="status"`（後果摘要已經是）。
- 註腳：依問題視角（§9.2）、儀表板重點問題卡（§9.1）、報表問題清單（§9.6）、我的交辦（§9.4a）。

**通知**（`MailEnabled` 且 `MailNotifyWorkOrders`，預設關）：交辦類通知（建單、新增成員、移交、取消、退回、代為結案、靜音暫停、靜音恢復，含夜間派工）一律寫入 outbox（`WorkOrderOutboxStore`，blob `work_order_outbox`，只存識別與該次操作資訊，單的內容在寄送當下才讀）；每天在「交辦摘要時刻」（`MailWorkOrderDigestTimes`，預設 08:00、12:00）各寄一封摘要給每位處理人，上午派的工 12:00 寄、之後派的工隔天 08:00 寄；站台停機跨過多個時刻時合併成一封（`WorkOrderDigestLastSentSlots` 記各時刻最後寄出日）；寄送失敗保留到下一個時刻重寄；處理人沒有 email 時項目保留並標記，派工畫面（建單、改派、拆出、日層級指派的成功提示）註明「處理人未設定 email，不會收到通知」，超過 7 天仍無 email 的項目清除。信件分「新交辦／新增成員／移交／取消／退回／代為結案／靜音暫停／靜音恢復」八段（退回段每張單一行：單號 N：{問題}，由 {操作者} 退回：{說明}；後三段空段不輸出、標題只在有時才列）。管理者代為結案通知該單處理人，內容帶結案狀態、原因與「問題再出現時會不會重新派工」（勾選之後不再自動派工＝不會；未勾選或已處理＝會）；靜音造成的暫停通知處理人，帶靜音迄日與「到期自動恢復」，靜音連同代為結案時只發結案那一則（帶靜音迄日，靜音期間不派工、迄日後再出現會重新派工）；管理者提前解除靜音通知處理人已恢復，靜音自然到期不通知。改派或拆出併入目標處理人既有的單時，目標處理人收到的是「新增成員」（帶移入件數），不是「新交辦」。通知原因寫入佇列前截到 500 字。移交、取消、退回、代為結案、靜音暫停、靜音恢復各段每張單只列單號、問題與該次操作（操作者、原因；代為結案另寫結案狀態與會不會重新派工，靜音暫停另寫迄日）；件數與主機名單排除停用主機，與畫面同口徑。只含不需動作的種類（代為結案、取消、移交、靜音暫停）時結尾寫「這些單不需要你再回覆」，靜音暫停另附「只看靜音暫停的單」的查看方式；含新交辦、新增成員、退回、靜音恢復時才寫「請至「我的交辦」檢視上列單號」。退回段另寫「這些主機已改回處理中，請重新處理並回覆」，取消段另寫「問題若仍出現，夜間派工可能重新派工」。靜音連同代為結案中途失敗時，仍進行中的單發靜音暫停。同一收件人同一時段的多筆管理者提醒合併成一段：明細以成員為鍵去重（上報為案件、沒有收件人為單號、派不出去為問題＋原因），同鍵留最新一筆，計數取去重後的數量。新交辦或新增成員的單在寄出時已沒有進行中成員的，改註「成員已結案、移出或主機已停用」。新交辦與新增成員兩段每張單列問題、台數、前 20 台主機名（超過寫「…（共 N 台）」）、白話說明、交辦說明與期限；自動派工以延續性偏好派回給上次修好的人時，該單註明「其中 N 件是復發」（`DispatchDecision.Recurrence` → `NightlyDispatchOrderLine.RecurrenceMembers`）。交辦與改派可勾「立即通知處理人」（`notifyNow`），該次項目不等摘要時刻，輪詢時（約每分鐘）單獨寄出。上報信（無法處理）維持即時；上報時沒有任何收件人（admin 群組成員都沒有 email）時，當下寫一筆系統稽核 `escalation_no_recipient`（含交辦單號），並把單記進「沒有收件人」清單（`MailNotifyState.NoRecipientEscalations`，單結案或不再有上報成員後不再計入）。**管理者提醒**：每趟夜間派工結束後（排程與情境驅動器同一個入口 `AdminReminderService.RunAfterNightly`），彙整四類（今天新上報只在站內提醒區顯示、不寄信）——上報超過 `EscalationReminderDays` 天沒人處理的成員（依案件的上報時間 `EscalatedAt` 起算（狀態轉進 escalated 時寫入、轉出清空、夜間掛接不動；升級前舊資料退回最後更新日），大於 N 天才算）、本趟派不出去的問題（夜間派工結果的 `no_candidate`，依問題＋原因彙整台數，存 `LastUnassignable`：每趟把本趟觀察到的項目合併進清單，連續兩個日曆日的執行都沒再觀察到才移除——任何範圍的趟都只會新增或更新，不會清掉沒處理到的項目）、上報時沒有任何收件人的單、反覆結案又復發的進行中成員（同主機同問題復發次數達 3 次，`AdminReminderService.RecurrenceReminderThreshold`；靜音中的問題與停用主機不列；結案為不處理類後不再列；與上報類同樣每 N 天至多提醒一次，去重鍵 `recurrence:{案件編號}`）；任一類不是 0 就為每位有 email 的 admin 群組成員各入列一筆 `admin_reminder`（不屬於任何單，帶各類筆數與明細文字，明細寫入前截到 4000 字），進同一套每人摘要，信分一段「【管理者提醒】」並指向「交辦總覽」。同一個成員（案件）每 N 天至多提醒一次，上次提醒日記在 `MailNotifyState.AdminReminderLastSent`（沒入列任何收件人時不記，不再逾期的鍵每趟清掉）；派不出去的問題每天至多入列一次。`MailEnabled`、`MailNotifyWorkOrders` 任一關閉、N＝0 或沒有任何有 email 的管理者時不入列；收件人停用或不存在時項目移除。（「收件人是目前操作者時不入列」只適用於交辦類通知；管理者提醒由夜間排程產生，沒有操作者。）信末寫「請至站台的「我的交辦」檢視上列單號」；有新交辦時另寫「新交辦請回覆處理狀態」。**站台網址與信件連結**：設定 `SiteBaseUrl`（含子應用程式路徑，例 `https://srv.example.com/lf`，可空；只取自這個設定、不取自請求標頭；儲存時必須是 http／https 完整絕對網址，含空白、ftp、只有主機名、帶查詢字串或片段、內嵌帳密（`https://user@host`）都拒絕）。連結只由 `MailLinks.Build` 組出（去結尾斜線、不出現雙斜線、保留子路徑），沒填時信件不含任何連結。交辦類各種通知（含取消）連到 `/handlers/{收件人編號}`「我的交辦」，不連到已收回授與的單或主機；只有退回段附「只看被退回的單」連結（`?flag=returned`；新交辦、新增成員不帶篩選，因這類信常在隔天 08:00 才寄，成員建立日已不是寄信當天），落點清單套用該篩選並顯示可清除的橫幅（連結只由 `MailLinks.MyWorkOrdersPath` 組出，未知的標記不進連結）；管理者提醒連到「交辦總覽」；問題上報信連到該交辦單（無單時連「問題查詢」）；高風險信、執行摘要、每日／每週摘要連到「問題查詢」。信件內的頁面名稱與導覽文字（`layout.js`）一致。診斷匯出把站台網址去識別化。

**API**（`api/work-orders`）：
| 端點 | 能力 | 說明 |
|---|---|---|
| `GET ?handlerId&groupId&source&eventId&status&handlerInactive&paused&resumedFromMute&unreadOnly&flag&sort&page&pageSize` | `Assign`／`ViewAll` | 清單；`pageSize` ≤ 100。`status` 另有 `todo`（待我處理：進行中且至少有一個待處理成員）；`sort` 另有推導鍵 `priority`（處理優先序）、`dueSoon`（期限最近）、`severity`；`flag`＝`returned`／`newToday`／`recurrence`／`observationExpired`／`dueSoon`，與 `status`、暫停、處理人等其他條件一律取交集，只看進行中且非停用主機的成員 |
| `PUT {id}/due-date { dueDate }` | `Handle`（處理人本人、單進行中） | 改期限；不可早於今天、不可晚於今天＋90 天（`WorkOrderReplyService.MaxDueDateDays`，前端 `MAX_DUE_DATE_DAYS` 同值），null 清除；稽核 `work_order_due_date` |
| `GET handler-groups` | `Assign`／`ViewAll` | 群組篩選選項（啟用中使用者群組） |
| `GET unread-count` | `Assign`／`ViewAll` | 有未讀回覆的單數 `{ count, escalated }`（SQL COUNT，側欄徽章用；`escalated`＝其中含至少一個上報中進行中成員的單數，徽章提示文字寫「其中上報 M 張」） |
| `GET {id}`／`{id}/members?status&page&pageSize&hostName`／`{id}/timeline` | 處理人本人／`Assign`／`ViewAll` | 詳情；成員每頁 ≤ 200；`hostName` 可重複，完全相符、不分大小寫、≤ 500 個 |
| `GET load-board?groupId`／`gaps?from&to&page&section` | `Assign`／`ViewAll` | 負載看板、待派試跑（`section` 只列單一段） |
| `POST bulk-reassign/preview`／`POST bulk-reassign` `{ workOrderIds, handlerId, notifyNow }` | `Assign` | 批次改派預覽（只讀）與套用；一次 ≤ 100 張，逐張回報 |
| `POST auto-dispatch/preview { from, to, source?, eventId? }` | `Assign` | 派工預覽（不落盤），與落盤共用試跑 |
| `GET dismissed/count` | `Assign`／`ViewAll` | 不再自動派工的問題數與台數 |
| `GET admin-reminders` | `Assign`／`ViewAll` | 管理者提醒的筆數與明細：`escalatedCount`／`unassignableCount`／`noRecipientCount`／`newEscalatedCount`（今天新上報）／`recurrenceCount`（反覆結案又復發）、`reminderDays`（設定值，0＝不寄信）、`thresholdDays`、`unassignableAt`（派不出去清單的彙整時間，null＝尚未跑過夜間派工）、`any`；明細 `escalated`（`workOrderId`、`issueLabel`、`hostName`、`days`）、`unassignable`（`issueLabel`、`reason`、`hosts`）、`noRecipient`（`workOrderId`、`issueLabel`）、`newEscalated`（同 `escalated`，`days` 恆 0）、`recurrence`（`workOrderId`、`issueLabel`、`hostName`、`recurrenceCount`），每類最多 50 筆 |
| `GET dismissed?page` | `Assign`／`ViewAll` | 被「不再打擾」擋住的項目（依問題分組、每頁 50 組）；每列含 `hostName`、`issueKey`、`status`、`closedBy`、`closedAt` |
| `POST dismissed/restore { hostName, issueKey }`／`dismissed/restore-issue { source, eventId }` | `Assign` | 恢復單筆／整個問題的自動派工；稽核 `work_order_dismiss_restore`；沒被擋住回 404 |
| `POST auto-dispatch { from, to, source?, eventId? }` | `Assign` | 立即派工（帶 `source`＋`eventId` 只派該問題）；稽核 `work_order_auto_dispatch_run` |
| `POST preview`／`POST` | `Assign` | 交辦預覽與建單（同一 request 形狀；`reopenHostIds` 指定要重新交辦的已結案或不再打擾主機，沒列的略過；回 `closedSkippedHosts`、`dismissedSkippedHosts`，預覽另回 `suggestedDueDate`） |
| `POST {id}/append`／`reassign`／`split`／`cancel` | `Assign` | 單操作；取消原因必填 |
| `POST {id}/return { note }` | `Assign` | 退回處理人（`escalated` 成員改回處理中）；說明必填 ≤500；無 `escalated` 成員或單已結案回驗證錯誤 |
| `POST {id}/seen` | 登入（僅 `Assign` 會寫入） | 標記管理者已看過（未讀回覆判定）；回 200＋`ApiResponse<bool>`，不具 `Assign` 時不寫入也回 200 |
| `POST candidates { hostIds, source?, eventId? }` | `Assign` | 手動派工人選（啟用且具 Handle；附可見台數、暫停、最近處理過同問題、負載、待處理件數、有無 email；排序：派工池成員 → 最近處理過 → 看得到全部主機 → 負載輕 → 帳號） |
| `POST {id}/admin-close { status, reason, blockRedispatch, caseIds? }` | `Assign`＋`Handle` | 代為結案；`caseIds` 限範圍 |
| `GET api/host-detail/{hostId}/orders` | 無能力標註（資料範圍過濾） | 主機詳情「這台的交辦」（§9.4） |
| `POST {id}/undo-close { closedAt }` | `Handle`（處理人本人） | 撤回當天最近一次結案；不符條件回 400 與原因 |
| `POST {id}/reply`／`POST reply-many` | `Handle`，限本人的單 | 回覆；回應帶件數 `cases` 與不重複主機數 `hosts`；多單回覆含別人的單時整筆 403 零寫入 |
| `POST reply-scope { workOrderIds, excludeCaseIds? }` | `Handle`，限本人進行中的單 | 只讀：回覆對象的不重複主機數與件數（跨單去重） |

稽核動作：`work_order_create`／`_append`／`_reassign`／`_split`／`_cancel`／`_return`／`_due_date`／`_admin_close`／`_auto_dispatch_run`，
`targetKind="work_order"`、`targetId`＝單號；處理人回覆（含多單一次回覆，逐張一筆）記 `handling_status`，同樣以單號為目標。

**規模**（本機 SQLite 壓測，`LF_SCALE_BENCH=1` 才跑的 `WorkOrderScaleBenchmarks`）：4000 台 × 10 天交辦預覽約 0.8 秒、
建單約 2.2 秒；4000 台 × 60 天背景逐日展開約 91 秒；750 台回覆約 0.3 秒；2000 台待派試跑約 3.8 秒；
4000 主機日夜間掛接含自動派工約 126 秒（不派工約 20 秒，差距是實際新建上萬件案件與逐日列的寫入成本，約 7 ms／台）。

### 9.5 `/permission-changes` 權限異動檢核（`ConfirmPermission`）
- **表格**（§8.6 慣例，`renderTable`＋`renderPagination`，不自製元件）。欄位：時間／選取（勾選欄，
  依 §8.6 第 6 條不排第一欄——展開箭頭固定插在首欄）／主機 (IP)／帳號／類別／異動說明／狀態，**點列展開**才顯示異動前後完整值、行為說明原文、對象、來源、
  EventId 與確認資訊——ACL 規則字串與 Security Descriptor 動輒上百字，塞進欄位一定爆版。
  表格上方有一鍵全部展開／收合（作用範圍為當頁）。
- **版面（設計系統 v3）**：每列主體是主機名（`lf-text-title`），IP 與時間用 `lf-text-data`，帳號操作者／目標用 `lf-text-label`＋`lf-text-meta`；
  展開列的欄位標籤一律 `lf-text-label`、技術值 `lf-text-data`；列內動作（確認為授權操作、標記為可疑、查看當日報告全文）都是列內動作按鈕（`outline-primary`，無框品牌色文字），
  會開視窗者帶 `aria-haspopup="dialog"`；確認視窗的確認鈕授權用主色、可疑用危險色。批次略過清單的原因是一般文字，不上紅字。
  解析不出鍵值的明細退回純文字（`lf-detail-plain`，允許任意位置斷行），超長無空白字串不撐破版面。
- **展開列的行為說明／異動前／異動後三欄共用同一個渲染函式**：保留原文換行，並依通用規則
  逐行拆成 key／value 雙欄表格（key＝行首或空白之後、長度 2～20、至少含一個字母或中日韓
  文字、其後緊接半形或全形冒號；冒號後為空者視為區段標題）。解析不到的行原樣單欄顯示，
  整段拆不出兩對以上時退回純文字。**解析規則不得綁定特定 EventId 或欄位名**——事件文字的
  格式由 Windows／NetIQ 決定，寫死欄位名會在對方改格式時整段失效。長度 2 的下限與「須含
  文字」這兩條不是美觀考量：安全性描述元的 `D:` 與時間的 `17:40` 正是靠它們才不會被誤拆。
- 「主機 (IP)」的 IP 取自主機主檔 `WebHost.IpAddress`，取不到且主機名本身是 IP 時用主機名
  （NetIQ 主機常如此），都沒有就不顯示括號。**不存 IP 快照**——IP 會變，顯示最新的才合理。
- 「帳號」兩行：操作者與目標帳號，皆顯示**短名**（`CN=…,OU=…` 取第一個 CN 值；
  `DOMAIN\name`、`name@domain`、SID、純短名原樣）。完整值放 `title` 與展開明細——AD 的
  完整 DN 動輒上百字，整串印在欄位裡會撐版又蓋掉重點。帳號顯示的單一出口是
  `AccountDisplayFormatter`（短名化，再套管理員自訂的**使用者名稱顯示規則**——
  設定頁 AD 分頁的 `AccountDisplayRules`，正則取代，見 §設定頁），前後端不各寫一套。
  規則只作用於顯示，資料庫存的是原始帳號，改規則後既有紀錄立即套用。
  缺值顯示「—」，**不猜、不填假值**。
- **展開列最下方的「原始訊息」區塊**：`rawText`（入庫上限 8000 字，只有升級後寫入的資料才有）
  存在時顯示全文；舊資料退而顯示 500 字截斷版的 `alertText` 並標註「僅存前 500 字」；
  彙總列標註它由多則合併、沒有單一原文；本機監控來源標註它由快照比對產生、
  沒有事件原文（不可把「無 rawText」一律歸因於升級前寫入）。等寬字、保留換行、高度上限內可捲動；
  內容是外部輸入，一律 `textContent`，也不送進 markdown-lite（那是 AI 產出用的，
  這裡要的是一字不改照實顯示）。
- 「異動說明」是後端產生的 `SummaryText`；類別中文標籤是後端的 `CategoryLabel`。
  **前端不維護第二套**——摘要規則或標籤散在前端，會和後端各自演化成兩種說法。
- **異動說明的句型規則**（`PermissionChangeService.GenerateSummaryText`，未展開就要看得懂
  「誰把誰加進哪個群組」）：
  1. 資訊順序一律「操作者 → 動作 → 對象」；操作者缺漏時改用被動句（本機監控來源恆無操作者，
     NetIQ 的 `sun` 欄也常缺），不留孤兒空格或「（未知）」這類佔位。
     4670「物件的權限已變更」依**物件類型**組句：物件名稱有值時「{物件名稱}（{物件類型}）」，
     常見的「物件名稱: -」則用「{物件類型} 物件」，並附處理程序的**檔名**（完整路徑不入句）。
  2. 句中帳號一律短名；**不含主機名與類別標籤**（同列已有各自的欄位；例外：`other` 與
     `other` 這個沒有專屬句型的類別，句首保留「類別標籤：對象」形式；`summary` 只保留對象，
     不重複類別標籤）；ACL 與稽核政策的
     安全性描述元（SDDL）不入句——那是展開明細的內容，塞進列表會把句子擠爆。
  3. 缺漏處降級為全形括號佔位字（對象依類別為「（未能解析群組名稱）」「（未能解析路徑）」
     「（未能解析對象）」「（未指定對象）」，成員為「（未能解析成員）」；**「（未能解析路徑）」
     只用於檔案／資料夾類**——Token、登錄機碼這類物件走 `object_acl` 的句型，說「路徑」是錯的）。舊資料的對象欄可能存著事件來源退路值，顯示層會辨識其形狀
     （`(EventId n)` 結尾或 `Event n`，且數字等於本列 EventId）視同缺漏——比對數字才不會把
     真的叫「Event 5」的群組誤判掉。
  4. 句子各段用同一個接合規則組出（全形標點兩側不加半形空格），不把空格寫死在字串裡。
- 關鍵字比對與展開明細呈現的是**資料庫原值**：既有壞資料的對象欄雖在說明句降級顯示，
  搜尋仍命中、展開仍看得到原值——證據層不改寫。
- **例行同步彙總列**（`change_type` ＝`例行同步（彙總）`、類別 `summary`）：AD 自動化程序的
  對稱異動達門檻時由後端合併產生（成對定義、門檻與特權群組例外見
  [DETECTION-SPEC.md](DETECTION-SPEC.md)「例行同步合併」）。顯示形狀：`Target` 為
  `{主機}（例行同步）`、異動前後為空、EventId 顯示「—」，說明句即 `AlertText` 原文
  （含推測原因與「未成對的異動仍逐則列出」）。**`EventId` 為 0 的舊彙總列在 DTO 映射時轉成
  null**，否則畫面會顯示「0」。展開明細另顯示「涵蓋時間：hh:mm～hh:mm（N 對）」（起訖同一主機日，故只印時分），
  資料來自 `covered_from`／`covered_to`／`pair_count`（欄位語意見
  [DB-SPEC.md](DB-SPEC.md)）；三者為 null 的列不顯示這一行。
- **異動前／異動後兩者皆空時整塊不渲染**：兩格都印「（無）」等於用兩列說「沒有內容」。
- 站台啟動時會清掉沒有明細可展開的每日總計列（`change_type`＝`權限異動（彙總）`），
  只跑一次（狀態存在 `permission_legacy_summary_cleanup`）。
- 前端展開明細的 key/value 拆欄與後端的欄位解析是**兩套規則**：前端只為了排版把原文拆得好讀
  （通用規則），後端要判定語意（區段感知＋官方欄名白名單，見 DETECTION-SPEC）。兩者對同一段
  文字的拆法可能不同，這是刻意的——展開明細呈現原文，語意欄位以後端解析為準。
- **時間語意**：`本機監控` 來源是快照比對，寫入時整批同一個時間戳，那是「偵測到的時間」
  而非事件發生時間。欄位標題附說明，不讓使用者誤讀。
- **篩選**：關鍵字（比對主機／操作者／目標帳號／對象／原始告警文字 `AlertText`——不是列表
  顯示的 `SummaryText`，那是 DTO 映射時才產生、資料庫沒有這一欄）、網段（CIDR／萬用字元／單一 IP，
  走 `CidrMatcher`；格式錯誤時錯誤訊息顯示在該欄位旁而非只在頁面頂端）、類別（多選，選項來自
  `GET api/permission-changes/categories`）、來源、時間範圍。條件記憶於 localStorage 並同步網址。
  **狀態不放進篩選列**——維持既有四個頁籤（待確認／已確認授權／可疑／全部），兩套並存會產生
  「頁籤選待確認、篩選選可疑」這種無解狀態。
- **批次核准**：勾選框只出現在待確認的列；跨頁保留選取；表頭全選三態；另有「選取全部符合條件」
  （走 `ids` 端點，超過上限時誠實告知筆數並請分批）。送出前 modal 預覽按類別與主機分組。
  回應是**逐筆結果**：已被他人處理／不在可見範圍／找不到的項目進 `skipped` 並顯示原因，
  其餘照樣成功——不做全有全無。
- **兩個來源**，每筆以 `PermissionChangeRecord.Source` 標示：`本機監控`（`PermissionMonitorService`
  比對本機群組成員與 WatchedFolders ACL）與 `NetIQ 事件`（`HostDayPostProcessor.RecordPermissionChanges`
  由該主機日 Security 事件推導，事件集合與中文類型對應是單一常數點；**只對 Windows 主機**產生，
  Linux 事件 EventId 恆 0 不適用）。舊資料無此欄位時畫面視為本機監控。NetIQ 這條的冪等鍵＝
  (主機, 事件時間, EventId, 告警文字)，跨執行的去重**逐主機日向資料庫現查**
  （`PermissionChangeStore.GetDedupeKeysForHost`，走 `(host_name_key, detected_at)` 索引，
  查詢範圍是該批事件的時間區間）；行程內另以「主機＋日期」層級的佔位確保平行處理下
  同一個主機日只處理一次。**不設每主機日筆數上限**：權限異動全數逐則入庫，每一筆都查得到、
  篩得到；量的控制交給依 `AuditRetentionDays` 的清理（依寫入時間，不是事件時間，見 DB-SPEC）。
  原始訊息（`raw_text`）入庫上限 8000 字，寫入每 500 筆一批——兩者都是量的上界，
  避免吵雜 DC 的單日數萬則把記憶體與資料庫體積推到沒有天花板。
- **操作者／目標帳號的擷取規則**見 docs/DETECTION-SPEC.md「權限異動類別」段（偵測層的事實來源）。
- API（讀取端點同樣需要 `ConfirmPermission`；儀表板的待確認數走服務層計數，不經這些端點）：
  - `GET api/permission-changes?q=&subnet=&category=&status=&source=&from=&to=&sort=&dir=&page=&pageSize=`
    → `PagedResult<PermissionChangeDto>`（`Total` 是套用篩選後的真實總筆數，畫面「共 N 筆」的來源）
  - `GET api/permission-changes/categories` → 類別 key 與中文標籤（篩選下拉的來源；
    **不可改成從當頁資料收集**，那樣沒出現在當頁的類別就選不到）
  - `GET api/permission-changes/ids` → `{ changeIds, total, truncated }`（僅待確認；與清單共用同一份篩選組裝）
  - 無法解析的列（`isUnparsed`，說明欄只有「無法解析細節」）在說明欄多一顆「原文」（共用的 `disclosure`，開合看箭頭與 `aria-expanded`；沒打開的原文列印時不印）：就地顯示原始事件摘要，優先未截斷的 `rawText`，舊資料退回 `alertText`，都沒有寫「（沒有可顯示的原始事件內容）」；
    可解析的列沒有這顆鈕（改看列展開明細）；原文是外部字串，一律 `textContent`。
  - `GET api/permission-changes/report?host=&date=` → 該主機該日的權限異動報告全文（`ReportViewDto`，查無回 null）
  - `PUT api/permission-changes/{id}/confirm`（單筆；已被他人處理時回 Conflict）
  - `POST api/permission-changes/confirm/batch` → `{ updatedCount, skipped[] }`（一次上限 500；
    標記為可疑時說明必填；稽核一次寫一筆，action `perm_confirm_batch`）

### 9.6 `/reports` 報表（全角色；user 限授權範圍）——主管的主要畫面，排版是重點

圖表以 Chart.js 呈現（§8.3），**圖表元素與統計數字可下鑽到實際項目**（§8.4）。

**查詢區間上限 366 天**（讓「去年整年」在閏年也完整）。超過時回明確的驗證錯誤並說出
目前選了幾天，**不靜默截斷**——截斷會讓使用者以為看到的是自己選的整段期間。
前端另有一道即時檢查，但後端那道才是保證。

**比較基準兩種**（`compare` 參數，無法辨識的值一律當 `previous`）：

| 值 | 語意 | 適用 |
|---|---|---|
| `previous`（預設） | 緊鄰前一段等長期間 | 7／30／90 天等短區間 |
| `yoy` | 去年同期（`AddYears(-1)`，閏年 2/29 → 前一年 2/28） | 年度比較 |

前端在區間 ≥ 180 天時預設選 `yoy`（長區間拿緊鄰前期比會把季節性混進來），
但使用者手動切換過就尊重其選擇、不再自動改回。

**比較期超出保留期時必須申報**（`comparisonOutOfRetention`）：`RetentionDays` 預設 180 天，
選「去年同期」時比較期的資料早已被清除，各項會是 0。不提示的話使用者會讀成
「去年完全沒問題」——這是最糟的一種錯，因為它看起來完全正常。提示分兩級：
比較期**整段**早於保留線（`comparisonOutOfRetention`，數字不具參考價值）與
**跨過**保留線（`comparisonPartiallyOutOfRetention`，數字被截而偏低），兩旗標互斥。
「對比去年同期」選項在算出來沒資料時附註「（超出保留期）」；長區間自動切 yoy
只在「保留天數足以涵蓋去年同期」（retentionDays >= 365 + 區間天數）時發生，
門檻由 summary 帶回的 `retentionDays` 推導，前端不寫死。
要做真正的年度比較，`RetentionDays` 需調到 760 以上，並靠 `RawEventRetentionDays`
把儲存量壓下來（見 docs/DB-SPEC.md 保留策略）。

**三個視角**（工具列裡的分段控制「總覽｜處理成效｜問題類型」，網址 `view=overview|effectiveness|category`，總覽不留參數、無效值退回總覽；
工具列的期間、比較、顯示範圍、列印、大螢幕三個視角共用；任何視角以不同的期間載入成功，其他視角就待重載、切過去才載入，處理成效重載中與失敗時收起圖表區）：

| 視角 | 回答的問題 | 內容 |
|---|---|---|
| 總覽（預設） | 現在是什麼情況、該注意誰、有沒有在變好 | 結論句；三個數字；主機清單＋問題清單並排；每天有幾台主機有風險（折線） |
| 處理成效 | 處理有沒有跟上、處理完還會不會再來 | 各時段的處理狀態（直向堆疊條）；未結案帳齡（分段細條）；結案後再發生（比例＋前 10 名） |
| 問題類型 | 哪一類在變多 | 類別 × 時間熱度表（格內數字，可下鑽） |

處理成效與問題類型各自一屏看完（`pages.css` 文件化的最小視窗 1536×864 以上）；總覽在 1920×1080 一屏看完，1536×864 不捲動就看得到結論、三個數字與兩份清單，走勢往下捲（繪圖區至少 120px 高，不壓扁；大螢幕模式另有規則，見下方「版面」）。更矮時內容區可捲動，不裁切。切到處理成效、問題類型才打該視角的端點（`reports-common.js` 的 `createViewState`／`loadViewData`，各視角自己的序號守門）；
期間條件改變時只重載目前視角，其他視角標記待重載。總覽留在 `reports.js`，另兩個視角在 `reports-effectiveness.js`、`reports-category.js`。

```
┌─ 工具列（一列）：近 30 天 · 10/12–11/10 · 對比前一期  [總覽|處理成效|問題類型]  [昨日|近 7 天|近 30 天|近 90 天] 更多條件 [大螢幕] [列印] ┐
├─ 總覽：結論句 → 三個數字（2fr 1fr 1fr）→ 主機清單（1fr）＋問題清單（1fr）→ 走勢                              ┤
└──────────────────────────────────────────────────────────────────────────────┘
```

> §4**一頁化**；**版面隨視窗自動縮放**：由外而內分配高度——
> `.lf-layout:has(.lf-report-page)` 綁 `100dvh`（`:has` 讓這組規則只作用於報表頁）→
> 圖表區 `flex:1` → 清單列依內容高度、走勢列吃掉剩下的高度（下限 px）→ `.lf-chart` 填滿卡片。
> Chart.js 本就 `responsive + maintainAspectRatio:false`，容器多高圖就多高，圖表程式碼不寫死像素高度。
> 實作要點：canvas 絕對定位（否則 canvas 高度回饋撐大容器形成震盪）、
> 圖表下限用 **px 不用 rem**（rem 會隨字級偏好與瀏覽器字級設定放大，選較大字級反而逼出捲軸）、
> 兩列用 CSS grid 而不是 Bootstrap `.row`（`.row` 的負 margin 直接當 flex 子項會讓高度算錯、多出幾像素的捲軸）。
> `.lf-content` 用 `overflow:auto` 而非 `hidden`：視窗矮到觸發下限時仍捲得到，不會被裁掉。
> ≤ 991px 單欄、自然捲動；列印整組解除高度綁定（圖固定 230px）。這兩組解除規則寫在 `pages.css` 報表區的畫面規則之後
> （樣式表載入順序 layout → pages，同權重後者勝出）。
> 結構上工具列（`#report-toolbar`）、第一排（`#report-kpi-area`）、圖表區（`#report-charts`）各自可單獨隱藏；
> 所有圖表集中在 `renderCharts()`，整頁重畫只呼叫 `renderAll()`；資料只經 `loadReport()`（序號守門）。

- **工具列一列**：左側「期間名稱＋日期與比較基準」（自訂日期寫「自訂期間」；顯示範圍非「全部」時接「 · 僅未結案」等）與視角分段控制（旁邊放「此視角不套用顯示範圍」），
  右側快捷期間（目前的那一顆呈選中狀態，手動改日期後都不選中）、「更多條件」、「大螢幕」（寬度 ≥ 992px 才顯示，見下方「大螢幕模式」）、「列印 / 存成 PDF」。起訖日期、比較模式、顯示範圍 chips 與「套用」
  收在「更多條件」面板（`filterDisclosure`；已套用數＝自訂日期 1＋比較模式非預設 1＋顯示範圍非全部 1，進頁已有套用時預設展開）。
  這頁沒有主要動作，只有面板內的「套用」是 primary。
- **結論句**（卡片上方；大字一句＋小字一行＋「?」說明）：文字只在伺服器組（`ReportVerdict.Build`，回應的 `verdict`＝`lead`／`notes`／`dataNotes`），畫面與「問這頁」讀同一份，不呼叫 AI。
  `lead` 依下表由上而下取第一個成立的；「沒結案」＝未處理＋處理中，單位是主機日（一台主機一天算一筆）。

  | 條件 | 大字 |
  |---|---|
  | 覆蓋資料為「無資料」且期間沒有任何風險 | 這段期間還沒有資料，看不出有沒有風險。 |
  | 顯示設定沒有列出任何風險等級 | 目前的顯示設定沒有列出任何風險等級。 |
  | 顯示範圍非「全部」 | 沒有符合「{範圍}」的風險／符合「{範圍}」的 N 筆風險都處理完了／符合「{範圍}」的風險有 N 筆沒結案[，其中 M 筆逾期] |
  | 沒有風險 | 這段期間沒有主機出現風險。 |
  | 全部結案 | 這段期間的 N 筆風險都處理完了。 |
  | 有逾期 | 還有 N 筆風險沒結案，其中 M 筆逾期。 |
  | 全部還沒處理 | N 筆風險都還沒處理。 |
  | 沒結案的都還沒開始 | 還有 N 筆風險沒結案，都還沒開始處理。 |
  | 有一部分還沒開始 | 還有 N 筆風險沒結案，其中 M 筆還沒開始處理。 |
  | 其餘 | 還有 N 筆風險沒結案，都在處理中。 |

  逾期那幾個字用風險狀態文字樣式並連到逾期明細（大螢幕不輸出連結）。`notes`（前兩列成立時不寫）：「N 台主機幾乎天天高風險」（高風險天數達期間八成、期間至少 5 天，吃完整排行）；
  保留期提示，或高風險與比較期間的增減（「高風險比前 30 天多 3 筆」「高風險和去年同期一樣多」）。
  **能不能比**由 `ReportService` 判一次：比較期間沒有任何分析紀錄（`comparisonNoData`；小字寫「比較期間沒有資料，先不比較增減」）、比較期間的第一天還沒有任何可見主機開始收資料（`comparisonPartiallyNoData`，剛上線的站台；小字寫「比較期間有一部分還沒有資料，先不比較增減」）、超出保留期（整段或一部分）、本期沒有資料、或風險等級全部隱藏時，
  `comparisonLabel`、`highRiskDaysDelta`、`affectedHostsDelta` 都是 null；小字、卡片與「問這頁」讀同一份，不各自相減。
  `dataNotes`（帶圓點）：「有 N 筆每日資料沒收到或不完整，實際可能更多」、「資料只到 MM/DD」。兩者的判定來自 `summary.coverage`（與顯示範圍、處理狀態、風險等級顯示設定都無關）：
  **缺漏主機日**＝期間內應有日誌分析紀錄的主機日卻沒有紀錄（含整晚取數失敗、完全沒有紀錄的主機日；同一個主機識別碼同日多列只算一天，已合併主機與存活主機同日各有一筆時可能少算、不會多算）
  加上缺口紀錄（資料不完整或 Security log 未讀取；與缺漏同一母體：啟用、未合併主機的日誌分析紀錄）；**資料落後**＝期間內最後一個有任何主機日誌分析紀錄的日期（`dataThrough`）
  早於「應有資料的最後一天」＝期間終點與 `ScheduleCalculator.ExpectedLastDataDay` 取早者——最近一個**已結束**的排程窗口實例的目標日（開跑日的昨天），排程未啟用時是昨天。
  窗口還沒跑完之前，昨天的資料本來就不該有，不算缺漏也不算落後（大螢幕整夜開著，否則每晚都會亮警示）；缺漏也只算到這一天。
- **三個數字**（每張整張可點，點進去那組條件查到的總數等於卡上的數字）：
  1. 還沒結案（`handling.openCount + handling.inProgressCount`）：副標寫這段期間共幾筆與高、中各幾筆（中風險被顯示設定隱藏時只寫高）；顯示範圍為「全部」時再加處理進度堆疊條「已處理／處理中／未處理」（三段相加＝期間內風險主機日總數，母體與儀表板待辦同一套
     `HandlingHistoryQueryService.GetTodo` 規則；寬度以 `--lf-share`、顏色以 `--lf-swatch` 傳入，不寫 `style` 屬性）與各段數字，全部未處理時只寫「還沒有任何一筆開始處理」；
     範圍非「全部」時改寫「符合「{範圍}」的 N 筆」、不畫條；只有「未指派」含已結案的，寫成「N 筆（含已結案）」。下鑽問題查詢帶 `statuses=open,in_progress`、風險層級高＋中、期間；顯示範圍為「未處理」時
     `statuses=open`、「未指派」時另帶 `unassigned=true`（此格自帶處理狀態條件，不再附加 `scopeDrillParams`）。
  2. 高風險（`kpi.highRiskDays` 筆）：副標寫與比較期間的增減（`comparisonLabel` 為 null 時不寫），下鑽高風險日清單。
  3. 出現過風險的主機（`N / M 台`，M＝`totalHosts`）：副標同上；顯示範圍「全部」時下鑽依主機清單，其他範圍下鑽高＋中風險日清單。
- **兩份清單**（各最多 5 列，整列可點；`ol > li > a`）：
  - 風險最多的主機：名稱有顯示名時寫「顯示名（主機名）」；第二行是最近一次的 AI 摘要標題；右側「30 天中 10 天高風險」「30 天都高風險」「中風險 3 天」（天數不超過期間天數；期間一天時只寫等級）。點列開 `/hosts/{id}`。
  - 最需要注意的問題：資料 `IssueRankingBuilder.Build`——與儀表板「重點問題」卡同一份投影（同一套 PriorityScore 排序，見 §9.1），標題旁的「?」說明排序依據。
    名稱用規則白話說明的第一句；沒有白話說明時寫「{類別}問題（還沒有白話說明）」，沒有白話說明或標題重複時第二行寫正式名稱，寫出來與否都放在滑鼠提示與報讀文字。
    右側「N 台，出現 M 天」。第二行的「本期新出現」只在前一段等長期間有資料可比時標（`previousIssuesComparable`，與比較模式無關；不可比時「問這頁」的備料也不寫「本期新出現」與前期台數）。點列開問題查詢的依問題視角。
  - 清單是空的時各寫一句（「沒有主機出現風險」「沒有需要注意的問題」）；顯示範圍非「全部」時，走勢與主機清單改寫「沒有符合「{範圍}」的主機」（問題清單不吃顯示範圍，不改）；結論句判為沒有資料時，兩份清單與走勢都寫「這段期間還沒有資料」。
  - 清單上方的說明（有才寫）：顯示範圍非「全部」時「不受「顯示範圍」影響」、統計整理中、「另有 N 個已有結論（未列入）」、「M 個靜音中（未列入）」（`concludedIssueCount`／`mutedIssueCount`，口徑同 §9.1）。
  - 卡片標題列：超過 5 項時「看全部 N 台」（顯示範圍非全部時寫「看全部」）／「看全部問題」；「下載 CSV」是完整清單，幾筆都在。
  - 主機清單以存活主機為單位：已合併主機的紀錄併到存活主機，同一天兩筆照算。
  - 報表的每週郵件另有「靜音中問題」段（目前靜音中的全部問題：問題、到期日、原因、設定者；為零不出現）。7 天內到期且本期仍在發生的靜音另由體檢報告提醒。
- **走勢**（「每天有幾台主機有風險」）：折線，最多三條——高風險紅線（2.5px）、中風險橘線（1.5px）、前期高風險灰色虛線，都不填色（`summary.previousTrend`，依「期間第幾天」對齊；比較期整段超出保留期或前期沒有任何分析紀錄時不畫；早於保留線或還沒開始收資料的日子 `highRisk`／`mediumRisk` 為 null，那幾天不畫點、表格留白、不下鑽，有資料的那天起照常）。
  線型不同，不只靠顏色區分；中風險被顯示設定隱藏時不畫；期間只有一天時畫出資料點；期間全為 0 時寫「這段期間每天都是 0 台」。保留「表格」切換與點資料點下鑽（點中哪條線就下鑽哪個風險層級）；
  長期間不另做彙總，座標軸 `ticks.autoSkip` 省略刻度。
- **數字來源與全站一致**：「出現過風險的主機」的分母＝可見主機總數（與儀表板 TotalHosts 同 `IVisibilityService`）；
  第一張卡的處理進度與「還沒結案」的母體由 `DayTodoCalculator` 內部強制（高、中風險日與顯示設定的交集，低風險日一律不算；
  `HandlingHistoryQueryService` 轉呼叫，與儀表板待辦、週報同一套規則）。
- **處理狀態顯示範圍（§5，收在「更多條件」面板）**：一組**單選** chip——全部（預設）／未結案
  ／未處理／未指派（單選讓每個數字都有明確母體，不用語意重疊的多 checkbox）。
  `HandlingHistoryQueryService.FilterByScope` **先過濾再聚合**：結論句、三個數字、走勢、主機清單反映同一範圍；
  問題清單、處理成效與問題類型兩個視角是獨立投影，不套 scope（視角分段控制旁寫「此視角不套用顯示範圍」）；前期對比套同一 scope 才可比；不能比較時不寫增減（條件見上面的結論句）。狀態推導與 `GetTodo`／問題查詢清單同源
  （`DayHandlingDerivation`）；「未指派」＝日層級無處理人且無進行中案件涵蓋。scope≠all 時
  低風險日一律排除（不在待辦語意內）、第一張卡不畫處理進度（母體已依處理狀態或指派抽掉一部分，
  進度沒有意義）。scope 存 URL（可分享；all 不留參數）、不入 localStorage（誠實預設）；
  三個數字的下鑽 URL 附帶對應 `statuses=`／`unassigned=true`，點進去的筆數與卡片數字對得上。
  點範圍 chip 後查詢先用該範圍，**載入成功才**成為目前範圍、chip 才亮起並寫回網址；失敗或已有更新的查詢時
  chip 與網址維持上一次成功的範圍。查詢前先檢查區間：起日晚於迄日（或含首尾超過 366 天）直接 toast 擋下，
  不送出請求也不換成骨架列，與後端 `from > to` 回 400 同口徑。
- **處理成效**（`GET api/reports/effectiveness`，`ReportEffectivenessService`；母體＝期間內高＋中風險日，套可見範圍、顯示設定、靜音排除，不套 scope）：
  - 分桶（`ReportBucketing` 單一出口）：期間 ≤ 14 天按日、15～120 天按週（週一起算，頭尾截在期間內）、> 120 天按月。不足整週或整月的桶，標籤加天數（`11/29（1 天）`、`2026/11（11 天）`，`bucketLabel`；問題類型的欄頭同一套）。
  - **各時段的處理狀態**：每桶「該桶產生的風險日」現在的已處理（含不處理、誤報、已知雜訊）／處理中／未處理（判定沿用 `HandlingHistoryQueryService.ClassifyDays`，與 `GetTodo` 同一份），直向堆疊條、顏色同處理進度；點「未處理」段下鑽該桶期間的未處理清單。
  - **未結案帳齡**：仍未結案的風險日距 `asOf`（期間內最後紀錄日）的天數，分 0–3／4–7／8–14／15–30／31+；合計＝總覽「還沒結案」（顯示範圍為全部時）。
  - **未結案三段**（`unresolved`，`ReportEffectivenessService`）：「未結案帳齡」下方拆成三段，各段寫明單位——**在處理人手上**（主機日；另列進行中交辦案件數與最舊天數）、**待派**（主機日；另列可派的問題×主機數）、**不需處理**（主機日：嚴重度未達、已知雜訊、不再打擾、靜音等不會派工的）。
    三段的主機日相加＝未結案主機日（對照式寫在測試裡）；案件數與「問題×主機」是另一種單位，只列在旁邊。待派與不需處理以主機為單位分主機日（近似，註解寫明）；待派試跑超過上限時兩段拆不開，直說「期間太長，無法拆開，請縮短期間」，不猜；沒有派工權限的人只看「待派與不需處理合計」（未結案扣掉在處理人手上）。
  - **結案後再發生**：單位「主機 × 問題簽章」；只算修好的：期間內最後一次被標為已處理（不處理、誤報、已知雜訊不列入）的紀錄日 D 之後 14 天內同主機同問題又出現（靜音當天不算）＝再發生；已處理那天有紀錄、該問題卻不在顯示中的問題清單（已靜音、嚴重度被隱藏）時不算一組；觀察未滿 14 天且未再發生的另列「觀察中」、不進分母；分母 0 時 `rate` 為 null，畫面寫「期間內沒有修好的問題可以評估」。前 10 名表格：問題、修好的主機、再發生。查詢次數固定（一次 `QueryLightweight`、一次問題處理狀態），不隨組合數成長。
  - 三個指標標題旁各一個說明圖示，文字取自回應的 `definitions`。
- **問題類型**（`GET api/reports/category-trend`，`ReportCategoryTrendService`）：類別 × 桶的「問題日」（主機 × 問題 × 日去重），套可見範圍、顯示設定、靜音排除；
  熱度表用 `renderTable`、單一色相五級淡階（`--lf-heat-1`～`--lf-heat-5`，只有最高一級接近實色），格內印數字，0 的格不上色不可點，非 0 的格下鑽問題查詢（`categories`＋該桶起訖），每格 `aria-label` 寫出類別、期間、數量；最右欄合計。
  列印時欄頭轉直排、格子縮窄，120 天按週的 18 段都排得進直式 A4 的紙寬。
- **配色**：語意色（高／中風險、處理狀態、類別、嚴重度）沿用 `core/charts.js` 的色盤，與儀表板一致；報表頁的模組內不寫色碼字面。
- **列印/匯出**：`@media print` 樣式（隱藏側欄與工具鈕、卡片不裁切）——主管列印或另存 PDF
  給上級是真實使用情境，排版好看必須含列印版面。三個視角依序全部印出、各自分頁；按列印時先補載入尚未載入的視角，載入失敗（或補載入途中被更新的請求取代）的那頁印「此部分未能載入」，該視角之後載入成功就恢復。顯示範圍不是「全部」時列印標題寫明「總覽：範圍；處理成效與問題類型不套用顯示範圍」。紙張版面寬度與畫面不同，`core/charts.js` 在進入與離開列印時讓現存圖表各重新量一次尺寸（沒載入 Chart.js 的頁面略過）；列印底色為白。開列印視窗前每張圖先依列印用版面重排並畫到完成（`charts.settleCharts`）。頁首除標題外另有一行（`#print-meta`，螢幕上不顯示）：「產製時間」「資料最後更新」（`coverage.dataThrough`，只有日期；總覽沒載入成功時寫「未能載入」，標題的期間也換成這次查的；直接開別的視角、總覽還沒查過時不寫這一項）「顯示範圍」「比較方式」。
- **完整 CSV**（F20-4）：總覽的走勢工具列與兩份清單的標題列各有「下載 CSV」（走勢經 `charts.attachToolbar` 的 `csvHref`，與畫面同一組期間、顯示範圍與比較設定）：
  `GET api/reports/export/{table}?from=&to=&handlingScope=&compare=`（`table`＝`trend`／`hosts`／`issues`；登入即可，服務層依可見範圍過濾，與 summary 走同一段查詢），整份資料不限清單列數。
  規則只在 `ReportCsv`：UTF-8 加 BOM、CRLF；含逗號、雙引號、換行的文字以雙引號包起；文字儲存格以 `=`、`+`、`-`、`@`、Tab、CR 開頭時前置單引號（公式注入防護，外部字串一律當文字）；數字以不分文化的格式輸出。
  列數上限 50,000（`ReportCsv.MaxRows`，程式常數；恰為上限放行），超過在開始寫回應之前回 400 並要求縮小期間；回應 `Cache-Control: no-store`，檔名 `report-{table}-{起}-{迄}.csv`。
- API：`GET api/reports/summary?from=&to=&handlingScope=all|unresolved|open|unassigned&compare=previous|yoy`
  （結論句＋KPI＋趨勢＋清單＋TotalHosts＋Handling＋前期趨勢＋套用的 HandlingScope 一次回傳）；`GET api/reports/effectiveness?from=&to=`、`GET api/reports/category-trend?from=&to=`
  （同一套期間規則與 366 天上限；三個端點的快取鍵都含可見主機集合）。
  **日期區間規則**（`QueryStringParsing.ParseDateRange` 是所有 controller 的
  唯一入口）：報表 `from > to` 回 400（不交換）、含首尾超過 366 天回 400；缺 `to` 預設昨天、
  缺 `from` 預設 `to` 往前 29 天。其他帶 from/to 的端點（records／ai／audit／handling）
  顛倒時自動交換、不設上限。這是對外行為變更：改版前顛倒區間會算出負天數繞過 366 天檢查，
  進 service 才被交換成多年區間。
- **大螢幕模式（戰情中心）**：只做在報表頁，不是全站功能；給放在戰情中心、整天開著沒有人操作的螢幕用。只顯示總覽視角：從其他視角進入時先切回總覽，離開時回到原視角（`createWallViewKeeper`）；不輪播。
  - **進入**：寬度 ≥ 992px 時工具列的「大螢幕」鈕顯示，按下後網址加 `display=wall`（`history.replaceState`，保留其他參數）、套用模式並嘗試瀏覽器全螢幕
    （被拒絕或不支援時只略過，模式照樣生效）。網址直接帶 `display=wall` 進頁時由**伺服器端**套用：`Reports.cshtml` 只在查詢參數 `display` 等於 `wall`（區分大小寫）時設
    `ViewData["DisplayMode"]`，`_Layout.cshtml` 依它在 `<html>` 輸出 `lf-wall` 類別，側欄、頁首、提醒區在第一次繪製前就不顯示；其他頁不設這個鍵，`<html>` 不加任何類別。
    寬度 < 992px 不提供：按鈕不顯示、樣式不套用（大螢幕樣式全包在 `@media screen and (min-width: 992px)`，所以列印也不受影響）、前端不啟動自動更新；視窗放寬穿越 992px 時即時生效。
  - **版面**：隱藏側欄、頁首、所有提醒區、報表工具列、走勢的工具列、清單的「看全部」與「下載 CSV」、「?」；數字、清單與圖表不可點（卡片不帶下鑽網址、清單列與逾期字樣不輸出連結與箭頭、圖表不掛下鑽），
    畫面上沒有可聚焦的互動元素，只有離開鈕。大螢幕專用標頭列（`#wall-header`）是唯一的說明文字：產品名稱、目前條件（與工具列同一次 `periodSummary()` 的結果）、「最後更新 HH:mm」。
    清單字級比一般模式大一級；一屏放不下時兩份清單改列 3 列，仍放不下時走勢圖縮矮、最低 130px；再放不下時內容區可以捲動。首次載入失敗的錯誤狀態不顯示「重試」鈕，靠自動更新下一輪重試。
  - **離開**：Esc；滑鼠移動時右上角出現「離開大螢幕」鈕（3 秒沒動作淡出、鍵盤聚焦時一直可見、`prefers-reduced-motion` 時直接顯示／隱藏）；
    由按鈕進入且已開全螢幕時，瀏覽器自己的退出全螢幕（`fullscreenchange` 且 `fullscreenElement` 為 null）也一併離開，由網址直接進入的不受影響。
    離開時移除網址的 `display` 參數、移除 `<html>` 類別、仍在全螢幕就 `exitFullscreen()`、停止自動更新並以一般模式重繪（恢復下鑽與工具列）。
  - **字級**：`--lf-wall-scale` ＝ `innerHeight / 1080`、下限 1，視窗改變時重算；根字級 `18px × 倍率`（蓋過使用者的字級偏好），三個數字 `64px × 倍率`、結論句 `40px × 倍率`
    （以 CSS 像素計：視窗高 1080 為 64px、2160 為 128px；作業系統縮放 200% 的 4K 螢幕 CSS 高度是 1080，數字是 64px、實體大小相同）。圖表文字由 `--lf-chart-text-size`／`--lf-chart-tooltip-size` 在大螢幕模式改指 sm／base（1080 高時座標 15.75px），隨根字級放大；倍率改變時重繪（DESIGN-SYSTEM §3a）。
  - **自動更新**：上一次載入**完成後**（成功或失敗）15 分鐘（`WALL_REFRESH_MS`，暫定）才排下一次，`setTimeout` 鏈、同時只有一個請求（`busy` ＋ `loadReport` 序號守門）；
    快捷期間每次以目前選的天數重算起訖（跨午夜自然前進一天），自訂日期固定；分頁不可見時不發請求，回到可見時若距上次完成已逾間隔就立刻載入一次、否則照原排程；
    自動更新與縮放重繪不顯示骨架列、不做進場動畫（首次載入照現行）。
  - **更新失敗**：保留畫面上的資料，標頭列以 `lf-text-alert` 寫「更新失敗，目前是 HH:mm 的資料」，1 分鐘後重試、連續失敗逐次加倍到 15 分鐘封頂（`wallWaitMs`），成功後訊息消失、回到 15 分鐘一輪；首次載入就失敗時沿用全頁錯誤狀態，同樣 1 分鐘後重試（電視開機時站台常常還沒好）。工具列與標頭列的條件文字只讀「載入成功時記下的快捷期間與比較模式」，不讀輸入欄——改了還沒按套用的條件不會被重繪畫成已套用。
    大螢幕模式下 `api.get` 一律 `silent`，不跳 toast。登入逾期（閒置 `Jwt:ExpireHours`，預設 8 小時，全站生效；連續登入最長 24 小時）沿用 401 導回登入頁並記住帶 `display=wall` 的原網址，沒有長效登入。
  - **結構**：狀態機與排程在 `wwwroot/js/pages/reports-wall.js`（`createWall(deps)`，視窗、文件、網址、計時器與取數／重繪皆注入，行為測試以假時鐘驅動）；`reports.js` 只接頁面元素
    （標頭列、離開鈕、字級變數、圖表轉接）與取數。

### 9.7 `/admin/rules` 規則維護（`Maintain`）
- **規則庫初始化**：`rules` blob 只有批次的 `RuleBootstrapper` 會初始化，全新環境（批次從未執行過）Web 開站即假設
  「批次至少跑過一次」，本頁對著不存在的 blob 直接拋例外（500）。Web
  `Program.cs` 啟動時現與批次共用同一份 `RuleBootstrapper.LoadContent`（搬至
  Core）冪等初始化——已存在只載入不覆寫，不存在才寫入內建種子；同時同步原廠
  種子鏡像（`IRuleSeedStore.Sync`），讓全新環境也能使用「回復預設」。不呼叫
  `RuleBootstrapper.Run`（那會連帶初始化 `KnownIssueCatalog` 的全域分類狀態，
  是批次分析時才用得到的，Web 不需要）。初始化失敗只記警告、不擋站台啟動。
- 清單（Id/類別/嚴重度/Origin/Enabled/已修改徽章/內建有新版標示）；
  列上只有「編輯」，停用／啟用、抑制、以此為範本建立自訂規則、回復預設、刪除收在「更多」選單並寫出文字（`core/row-menu.js`，與問題查詢依問題視角同一份）；
  編輯表單（builtin 無刪除鈕、有「回復預設」含前後對照確認）；抑制管理頁籤（規則/範圍/事由/到期/建立人與時間；
  頁籤頂端一段收合式「什麼情況用哪個工具？」決策表——靜音／抑制／統一標記／不再打擾各一列，
  畫面文字只寫在 `core/alert-tools-table.js` 一處，設定頁「自動派工」段共用，連到說明書 `#alert-tools`；
  完整對照見 [RULES-SPEC.md](RULES-SPEC.md)「讓告警安靜的工具」）；
  規則異動史（稽核過濾 `target_kind=rule`）。**儲存前後端執行規則驗證**（欄位合格、遮蔽、關聯層覆蓋——
  共用驗證邏輯位於 Core），驗證不過拒絕儲存並逐條顯示問題。
- **規則試算**（F19-2，編輯視窗「試算」鈕 `#rule-trial-run`，`POST api/rules/trial`，`Maintain`，`[SkipDataVersionBump]`，唯讀、不寫任何資料）：調整門檻、嚴重度或重大旗標時，把草稿規則套在近 30 天既有的問題子列上，
  回「命中主機日 N → M」「重大主機日」「會被派工的（主機, 問題）N → M」（`RuleTrialDto` 的 Before／After；重用正式分析的判定，不另寫第二份）。資料來源只到問題子列、不重讀原始事件，所以門檻調低、嚴重度或重大旗標調高、範圍變大的結果標示為**下限估計**（低於舊門檻而沒被記錄的事件看不到）；
  訊息內容條件是分析當下才比對，試算沿用已記錄的命中結果。新規則「→」前是 0；不支援試算的規則（例如趨勢類另有草稿試算）回 `supported=false` 與原因。連按時以請求序號守門，慢的舊回應不蓋掉新結果。
- **AI 草擬說明**（編輯視窗「AI 草擬說明」鈕 `#rule-draft-run`，「處置知識庫」開合鈕旁；`pages/rule-draft.js`；`POST api/rules/ai-draft`，`Maintain`，`[SkipDataVersionBump]`，不寫入規則）：
  依表單當下的平台、比對條件、類別、嚴重度、重大旗標、門檻與「說明」欄草擬「白話說明」「不處理的影響」「常見原因」「處置步驟」。這些欄位整段經 `PromptDataFence` 包進資料界線，超長由 DTO 上限擋下；
  沒有任何比對條件也沒有說明時回驗證錯誤、不呼叫 AI。模型回固定四鍵的 JSON（走 `AIService.ChatJsonAsync`，不快取，逾時與輸出上限同對話），提示要求白話台灣繁中、沒把握就留空；說明與影響各截到 500 字，原因與步驟各至多 8 項、每項 200 字。
  AI 未設定（`GET api/ai/status`）時按鈕不出現；內容會送外部服務、排程分析執行中時在按鈕下方提示。每人 60 秒 6 次（`ManualAiThrottle`），冷卻與併發走全站 AI 閘道；AI 未設定或冷卻中不送出、不扣次數、不寫稽核。失敗就地說明、表單不變。
  只填空欄；已有內容且草稿不同的欄位，草稿列在欄位下方，按「覆蓋」才換（視窗內就地確認，不疊開第二個視窗）。AI 留空且表單也空的欄位標「AI 沒有把握，請自行填寫」。
  有填入時顯示「以下由 AI 草擬，請核對後再儲存」，並以 `markModalEdited` 讓關閉保護視為已編輯。視窗關閉或換一條規則時提示清掉，晚到的回覆丟棄；執行中可按「放棄」。放棄、關閉視窗與離開頁面都會中斷請求，讓出 AI 名額。
  真的送出 AI 的每一次寫稽核 `ai_rule_draft`（對象＝規則 Id、操作者，`detail` 只有結果 `ok`／`failed`／`cancelled`，不記草稿）。
- **規則直達與版本衝突**：網址帶 `?ruleId=`（交辦單頁與問題查詢的「調整這條規則」，`ruleEditUrl`）載入完成後切到該規則的平台頁籤並開編輯，找不到時 toast「找不到規則…可能已被刪除」。
  `RuleDto.Version` 是該條規則的內容雜湊（不新增欄位），編輯既有規則儲存時 `SaveRuleRequest.Version` 必填，空白或與伺服器當下不同＝`ConcurrentUpdateException`→409（`conflict`，訊息「這筆資料剛被其他人修改，請重新載入後再改」），整筆不寫入；
  畫面保留剛填的內容、顯示常駐訊息與「重新載入」，不自動覆蓋。規則的停用、刪除、回復預設、匯入也在同一個臨界區內套用，找不到規則時給明確提示；新增沒有舊版本。
- **快速篩選 toolbar**：狀態／來源／抑制單選 chip，嚴重度／類別多選 chip，
  排序＝嚴重度/類別/門檻。chip 各自獨立可疊加。詳情頁「誤報」
  提示的 `?search=` deep-link 開頁自動帶入搜尋字。
- **雙平台三分頁**（詳見 [LINUX-RULES.md](LINUX-RULES.md)「Web UI」段）：頁內分頁為 **「Windows規則｜Linux規則｜告警抑制」**。兩個規則分頁共用同一套清單／篩選／排序／計數元件，
  只差 `Platform` 過濾；搜尋 placeholder 依平台調整（Windows「來源、Event ID」／Linux「program、訊息關鍵字」）。
  另有 PRTG 平台（chip），比對區塊為規則代碼、門檻與「sensor 分類」下拉（「全部分類」＋六個分類；代碼選沉默裝置時停用並清空），
  列表門檻欄與卡片在有分類時加「（分類名稱）」。四條數值趨勢規則（`disk_free_trend`、`memory_used_trend`、`cpu_load_trend`、`ping_latency_trend`）
  鎖定對應分類、改顯示各自的趨勢門檻欄位與草稿試算區（§9.9e-1），列表門檻欄顯示低水位或「目標 {值}{單位}」；啟用條件由後端檢查（PRTG-SPEC §9a）。
  編輯彈窗的**比對欄位區塊依平台切換**（Windows：來源比對＋Event ID＋全部事件；Linux：Program 比對＋
  正規化事件名＋訊息子字串），類別／嚴重度／門檻／重大／知識庫／啟用完全共用。新增規則的平台由所在分頁
  決定且建立後不可變更（`Platform` 與 `Origin` 同屬身分欄位）。告警抑制分頁加「平台」欄與篩選，
  「抑制此規則」的主機下拉**依規則平台過濾**（Linux 規則只列 Linux 主機）。
- **抑制範圍 Host／Group／Site**：「抑制此規則」modal 新增「範圍」下拉（單一
  主機／主機群組／全站），依選擇切換對應的目標欄位（主機下拉／主機群組下拉／不需額外目標，
  三擇一顯示）。抑制列表「範圍」欄以文字呈現目標（「主機 SRV-01」／「群組 IIS 前端」／
  「全站」）。`RemoveSuppression` 端點的目標用 query string（`?scope=&host=&hostGroupId=`），
  不放在 `{host}` path segment——Group／Site 範圍沒有單一 host 可放進路徑。
- **Group／Site 抑制的影響面預覽**：
  範圍選 Group／Site 時送出前先打 `GET api/rules/{id}/suppression-preview?scope=&hostGroupId=`，
  以確認對話框顯示「此抑制將影響 N 台主機；過去 14 天該規則在這些主機上共命中 M 次」
  （Linux 規則附「同來源程式合計」註記；PRTG 規則依 EventKey 前綴計數，分類規則為同代碼上限值，見 docs/PRTG-SPEC.md §9）再送出；預覽呼叫失敗不擋抑制流程（api.js 已 toast
  顯示錯誤，只是少了規模資訊）。範圍切到 Site 時「生效天數」欄空白會自動帶 30（可清空改回永久）。
- **同一個目標與範圍已經有抑制**：同鍵只留一筆。
  - `POST` 的 `replacesCreatedAt` 是要取代那一筆的建立時間，沒帶就是新增。現有未到期的一筆和它不同時回 409（`conflict`，訊息寫出舊筆），不覆蓋；那一筆已解除或已到期時直接建立。
  - 建立、解除、刪除規則三處寫入都經 `ISuppressionStore.Update`，在臨界區內讀改寫。
  - 前端的送出與舊筆比對只在 `core/suppression-post.js`：收到 409 就重讀清單找出那一筆，找不到代表已解除，當新增再送。
  - 規則頁視窗開啟時重讀清單，換範圍、主機、群組時重新比對；有舊筆就寫出它的 `summary`，送出鈕改為「取代」（含送出後才收到 409 的情形）。
  - 風險日詳情的「抑制此關聯模式」與總量抑制用確認框問「取代」或「保留原本的」，以其他方式關掉視為整個不做。
    「不再顯示」面板就地寫出舊筆，「套用」改為「取代」，改任何答案就恢復。「已知雜訊」後的抑制不取代、不詢問，照常標記並說出原本的期限。
  - 期限一律寫最後一個有效的日子（`lastValidDate`，換算在 `RuleSuppression.LastValidDay`），清單、體檢報告、執行輸出同一個算法。
  - 取代時稽核摘要寫「取代」，內容帶舊的原因、期限與建立人。
- **內建規則升級**：
  庫內種子版本落後內建種子時頁頂顯示橫幅「內建規則有更新 vX→vY」→「預覽差異」modal 逐條列
  新增／更新／略過／衝突（衝突＝使用者改過的 builtin）→「套用」（附 checkbox「連同已修改的
  內建規則一併覆蓋（保留啟用狀態）」＝`--overwrite-builtin` 語意；custom 規則永不觸碰）。
  分類與套用邏輯在 Core 純函數 `RuleImportPlanner.BuildPlan/Apply`；Web 是唯一的入口，
  套用走既有儲存前驗證管線，寫稽核 `rule_seed_import`。
- API：`GET api/rules`（全量清單）、`POST api/rules`（新增或更新，`SaveRule`）、`POST api/rules/validate`（儲存前驗證）、
  `POST api/rules/disk-trend-preview`（磁碟趨勢規則試算）、`POST api/rules/trial`（規則試算）、`POST api/rules/ai-draft`（AI 草擬說明）、`DELETE api/rules/{id}`、
  `GET api/rules/{id}/restore-preview`、`POST api/rules/{id}/restore`、`PUT api/rules/{id}/enabled`、
  `GET api/rules/suppressions`（全部抑制清單）、`POST/DELETE api/rules/{id}/suppressions`、
  `GET api/rules/{id}/suppression-preview`。
  `RuleSuppressionDto` 帶 `lastValidDate`、`suppressedBy`、`createdAt` 與說明句 `summary`（原因、期限、建立人，後端組好）。
  `RuleDto`／`SaveRuleRequest` 帶 `Platform`＋三個 Linux 比對欄位；`RuleSuppressionDto` 的 `Platform`
  由 RuleId 反查帶出（非新儲存欄位）。維持單一端點回全量、前端分平台呈現（規則量級小，不需分頁端點）。
  規則升級另有 `GET api/rules/import-status`、`GET api/rules/import-preview?overwriteBuiltin=`、
  `POST api/rules/import-apply`。
- **抑制目標四型**：「告警抑制」分頁新增「目標
  型別」欄＋篩選 chip（規則／簽章／關聯／音量），非規則目標的列顯示 `TargetLabel`＋`Platform`
  （無 `RuleId` 可查詢）。新增／解除統一走絕對路徑端點 `POST/DELETE /api/suppressions`（不綁
  `ruleId`，`AddSuppressionRequest` 依 `TargetType` 帶對應欄位）；`{ruleId}/suppressions`
  端點內部委派同一份 `RuleAdminService` 邏輯。規則清單列上有抑制時顯示
  抑制筆數徽章＋前 3 筆 tooltip 預覽（`RuleDto.SuppressionCount`／`SuppressionPreview`，範圍最寬
  的排最前——Site > Group > Host）。**新三型（簽章／關聯／音量）目前僅支援 `Host` 範圍**
  。
- **比對順序改唯讀＋遮蔽警告文案收斂**：規則的比對順序＝清單順序（第一個
  命中的規則生效），本頁不支援拖曳調整，`RuleDto.MatchOrder` 唯讀顯示；遮蔽警告文案移除「請調整
  順序」等操作提示（改成純陳述「本頁不支援調整規則順序，順序由建立先後決定」），避免暗示一個
  UI 做不到的動作。
- **主機下拉改伺服器端搜尋**：抑制目標主機選擇器改用 `ui.js` 的
  `searchableHostSelect`（輸入關鍵字 debounce 300ms 打 `GET /api/admin/hosts?query=&os=&pageSize=50`），
  不用一次性 `pageSize=200` 全量下拉——大規模環境下主機清單過長時可直接輸入關鍵字篩選。
- **畫面層級（設計系統 v3）**：規則表每列的主體是白話說明（`lf-text-title`），規則 Id、比對樣式與順序用 `lf-text-data`，門檻與類別用 `lf-text-meta`；
  規則驗證結果（不合格／請注意／通過）與回復預設的「內容相同」提示走 `statusNote`，逐項問題列在其下；抑制清單的目標名稱是主體。
  必填欄位的星號是不帶顏色的符號，必填與否以 `required` 屬性和送出時的驗證訊息表達。
- **範本套用可停用原規則**：套用規則範本時新增「停用原規則」勾選（先建立新
  規則、成功後才停用來源規則，避免建立失敗卻已停用原規則的中間態）。

### 9.8 `/admin/users`、`/admin/hosts`、`/admin/groups`（`Maintain`）
- 使用者：清單/編輯/停用、所屬群組指派；**點列進入使用者詳細頁（§9.8a）**。
  清單欄位含**上次登入**（`WebUser.LastLoginAt`，可排序；null 顯示「從未登入」——
  帳號建了但人沒來過是需要被看見的狀態，不是普通空值）。
  **快速篩選 toolbar**：狀態／角色單選 chip（角色選項來自現有群組去重）＋群組多選 chip，
  排序改表頭點擊（帳號/顯示名稱/上次登入/狀態，見 §8.6-2），本地分頁。
  **狀態預設「啟用」**：日常維護看的是現在還在職的人，
  停用帳號是歷史事實、只在查舊帳號時才需要；chip 仍可切「全部／停用」，不是藏起來。
  **一次新增多筆**：新增 modal 單筆／多筆切換——多筆模式
  只填帳號 textarea（一行一個，也接受逗號分隔）＋所屬群組，顯示名稱預設＝帳號、Email 留空
  （之後 AD 登入時自動補上，見 #8）；送出前比對既存帳號，有帳號已存在就先問：「覆蓋權限」用這批勾選的群組
  取代它們原有的群組，「只新增其餘」保留它們原樣、只新增尚未存在的；按 Esc 或關掉視窗就整批不做，視窗與輸入保留
  （`POST api/admin/users/batch`，覆蓋走既有 `SetUserGroups` 保留 Before/After 稽核，上限 100 筆）。**AD 登入自動補資料（#8）**：只填帳號的使用者首次以 AD 登入時，用同一次驗證取得的
  AD 屬性補齊顯示名稱與 Email（只補「視同未填」的欄位——DisplayName 為空或等於帳號、Email 為 null；
  手動填過的值不覆寫），寫一筆「AD 登入自動同步」稽核。
- **編輯一次送出與版本衝突**（M，CU-12）：使用者編輯視窗的基本資料與群組在**同一個請求**（`POST api/admin/users`）送出、同一個版本比對：`UserDto.Version`（內容雜湊，不新增欄位）開窗時讀到、`SaveUserRequest.Version` 帶回，
  帳號已存在時必填，空白或不同＝409、整筆不寫，不會出現「名稱存了、群組沒存」，只改群組也不會把顯示名稱改回開窗時的舊值。409 時畫面保留使用者剛填的內容、顯示常駐訊息與「重新載入」，使用者按了才換成伺服器的最新值。新增撞到別人剛建立的同一個帳號只說明「已經有這個帳號」，不給「重新載入」（會關掉視窗、丟掉已填內容）。
  常駐訊息與按鈕和主機、規則視窗共用一份（`core/conflict-notice.js`），按鈕上方寫「重新載入會換成最新內容，剛才填的不會保留。」
- **群組即時摘要**（F18-1，`GET api/admin/users/group-preview?userId=&groupIds=&active=`，`Maintain`；`userId` 省略＝新增中的使用者）：依目前勾選、尚未儲存的群組算出並顯示三行——能力（中文，含負責人隱含能力）、可見主機台數、是否在派工池
  （在池但沒有處理能力時寫「不會被派單」；勾選的群組中有停用的另提醒）；勾選或取消群組、切換啟用都即時更新，連點以請求序號守門；不寫入，規則全在後端（`UserGroupPreviewService`，沿用既有的能力與可見範圍判定）。
- **停用或暫停接單前先確認**（L12）：把啟用帳號改成停用，或打開「暫停接單」前，先查處理人摘要；名下有進行中的單時顯示「N 張進行中的交辦單、M 件」（件數不含暫停單，張數含）並讓管理者選「一併改派」（儲存後進交辦總覽，已篩該處理人並勾好該員名下的單，進入 §9.4b 批次改派）或「先不處理」（照常停用）；取消＝這次變更不做；沒有單或查不到摘要時沿用儲存後的 toast 提示。
- **暫停接單只對派工池成員顯示**（U1）：「接單」欄只有屬於任一啟用中派工池群組的使用者才有「暫停接單」切換，其餘顯示「—」；已經暫停的人一律保留開關（不在池內也要能取消暫停）。
- **主機群組的「看得到的派工池群組」欄**（F17-3）：主機群組清單多一欄，數量來自後端（`visiblePoolGroups`）：「N 個」；0＝沒有任何派工池群組看得到、群組內主機不會被自動派工，標警示「0 個，不會被自動派工」並附「去授權」（切到授權矩陣頁籤）；
  群組停用、沒有啟用主機或派工池沒有可接單成員時不適用，顯示「—」。批次設定群組後若目標群組沒有任何派工池看得到，當場提示並附「去授權」。口徑：池內一位可接單成員看得到該群組全部啟用主機才算看得到。
- **畫面層級（設計系統 v3）**：使用者表主體是帳號（`lf-text-title`），顯示名稱與 Email 用 `lf-text-meta`，上次登入用 `lf-text-data`，「從未登入」用 `lf-text-meta`；
  主機表主體是主機名（`lf-text-title`），IP 用 `lf-text-data`，來源、OS、角色描述用 `lf-text-meta`；
  **只有「未回報」的最近回報時間用 `lf-text-alert`**（風險狀態），待辦佇列卡的數字用一般標題色、不上黃字。
  「尚未於 NetIQ 維護頁新增任何 Sentinel」提示、批次登錄結果與批次取代群組警告走 `statusNote`。
  主機頁的狀態／群組／OS／PRTG 四組 chip 在窄螢幕換行，不撐出水平捲軸。
- 主機：清單（名稱/IP/**OS**/Sentinel/負責人/群組/last_report_at/active）、編輯（role_desc/**os**/群組/負責人）、
  解除合併；新舊主機合併只有 `POST api/admin/hosts/merge`（寫 `merged_into` 墓碑），畫面上沒有入口。
  **快速篩選 toolbar**：狀態單選 chip（本機/NetIQ/待歸屬/IP衝突/未回報/未分組/已停用）＋群組多選 chip，
  排序改表頭點擊（名稱/來源/IP/OS/角色描述/最後回報，見 §8.6-2）。
- **新增主機不覆蓋既有主機**：表單新增時 `POST api/admin/hosts` 帶 `isNew: true`，名稱（不分大小寫）已存在就回 400（`name_taken`）、什麼都不寫；
  訊息依主機狀態說下一步：已併入別台→先解除合併，停用中→按「編輯」重新啟用，其他→按「編輯」修改。
  被拒絕時視窗與輸入保留，並重載清單（訊息叫人到清單找它）；儲存鈕不等重載完成就恢復。
- **主機一次儲存、版本比對**：基本欄位、群組、負責人在同一個請求（`POST api/admin/hosts`）送出。`HostDto.Version`（`HostVersion.Of`，不新增欄位）開窗時讀到、`version` 帶回；
  名稱已存在又沒帶 `isNew` 時版本必填，空白或不同＝409、整筆不寫。版本涵蓋 IP、所屬 Sentinel、角色描述、作業系統、分級、啟用、併入哪一台、群組與負責人；
  最後回報時間、顯示名稱、是否大量、IP 更新時間、Sentinel 名稱由批次或改名同步寫入，不參與，寫入時沿用現有值。撞名檢查、版本比對與寫入在同一個臨界區（`IHostStore.SaveByName`）。
  `groupIds`、`ownerUserIds` 省略（null）＝不動，空清單＝全部拿掉；表單跟開視窗當下不同才送。負責人有變、或啟用狀態有變而新舊任一方有負責人時推進權限版本。
  稽核分基本欄位（每次都記）、群組、負責人（有改才記）三筆。409 時視窗內顯示常駐訊息與「重新載入」（`GET api/admin/hosts/{id}`），已填的內容留著，按了才換掉（清單與勾選中的同一台也一併更新）。監看範圍清除中是 `scope_purge_busy`，照後端訊息顯示、不給「重新載入」。
- **選項清單沒有的現值**：主機身上的 Sentinel、群組、負責人若不在表單的選項清單裡，保留成一個選項，不會因清單過舊被當成取消。
  送回的 Sentinel 名稱等於現有名稱、但那台 Sentinel 已刪除時，保留原歸屬與「來源已移除」標記；換成別的 Sentinel 或改成沒有歸屬才清掉標記。
  沒換 Sentinel 時寫入沿用現有名稱；本來掛著 Sentinel 的主機送回查不到的名稱（開著表單時那台改了名）回 409，讓使用者重新載入。
- **已停用的負責人**：編輯主機與編輯問題設定都列出原本就掛著的停用者，標「（已停用）」、預設勾選，取消勾選才移除；新增時與其他停用者都不列。
  後端只擋「這次新加入」的停用者（`NameFormat.EnsureNoNewInactive`，單台主機與問題設定共用）；批次指派負責人的「加入」與「取代」帶停用者一律擋，
  「移除」不擋。批次視窗只有選「移除」時另外列出掛在勾選主機上的停用者（標「（已停用）」），切換模式時還在清單上的勾選保留。「全選符合目前篩選」的 `GET api/admin/hosts/ids` 一併回傳各台的負責人編號（`ownerUserIds`），別頁主機上的停用者同樣列得出。
  三個批次視窗上方的名單只逐台列出看得到現況的主機；「全選符合目前篩選」選到、還沒翻到那一頁的主機手上只有編號，合併成名單最上面一句「其中 N 台沒有逐台列出，一樣會套用」；翻到那一頁就換成完整的主機。
- **作業系統欄位**（詳見 [LINUX-RULES.md](LINUX-RULES.md)「主機 OS 標記」段）：`WebHost.Os`（`windows` 預設／`linux`）
  決定這台主機套用哪個平台的規則面。三條寫入路徑（主機頁編輯、NetIQ 單筆／批次登錄、
  掃描精靈）一律經 `WebHost.NormalizeOs` 正規化（大小寫與空白不拘、不合法值擋下），儲存值恆為小寫。
  清單加 OS 欄與單選 chip 篩選（`GET api/admin/hosts?os=`）。
  **NetIQ 單筆／批次登錄與掃描精靈的 OS 只套用在本次新增的主機**——既有主機（含來源移除後重新啟用的主機）的 OS 一律不動，
  與群組指派同一原則：匯入不是隱性改設定，而改 OS 等於把既有主機的偵測面整個換掉。
- **主機分級**：`WebHost.Tier`（`core`／`standard`（預設）／`test`，經
  `WebHost.NormalizeTier` 正規化，同 `NormalizeOs` 慣例）純人工分類，不影響規則面或批次
  行為——只供 §9.1／§9.6 的 PriorityScore `tierW` 權重與清單/詳情頁徽章使用。主機頁單台
  編輯下拉＋批次設定（工具列「批次設定分級」，`PUT api/admin/hosts/tier/batch`，同批次改
  群組一次 `MutateBatch` 完成整批）；NetIQ 單筆／批次登錄與掃描精靈皆為選填欄，只套用在
  本次新增的主機（同 OS 原則）。**沒有 hosts.csv 匯入路徑**，沒有獨立的 CSV
  匯入器可掛這個欄位，掃描精靈是現存匯入路徑唯一的選填欄入口。
- 主機清單**為伺服器端分頁＋搜尋＋篩選**：`GET api/admin/hosts` 改參數化
  （`HostSearchRequest`：query/status/sentinel/groupIds/**os**/prtgMap/sort/**dir**/page/pageSize；`prtgMap` 為 mapped／conflict／unmatched）回傳 `PagedResult<HostDto>`；
  chip/搜尋/排序/分頁全部觸發伺服器查詢，不再一次載入全部主機到瀏覽器二次篩選。搜尋輸入 300ms 防抖。
  IP 衝突偵測沿用 `INetiqHostService.GetOverview()`。「未回報」定義與儀表板計數卡同一套（啟用中、沒有併入別台、兩天沒回報，唯一判定 `HostAdminService.IsSilent`）。
  未回報主機的狀態徽章另加一顆 PRTG 現況（`HostDto.PrtgHint`／`PrtgHintStale`：PRTG 監測異常／PRTG 有回應，原因待查／PRTG 無資料／沒有對應 PRTG，資料過期加註「（資料較舊）」），只算本頁，語意見 docs/PRTG-SPEC.md §9。
  「沒有對應 PRTG」徽章只有具 `ViewAll` 的使用者才是連結（`/admin/prtg?focus=unmatched&hostId=N#mirror`，主機頁以 `getCurrentUser` 判斷）；其他人看到純文字徽章，因為未對應清單端點要 `ViewAll`。PRTG 維護頁讀到參數後，第一頁載入未對應清單時帶一次性的 `pinHostId`（`GET prtg-unmapped-hosts`，選用；該台在未對應集合內就排在整份清單最前面，其餘順序與總數不變，不在集合內當沒給），並把參數從網址移除（`replaceState`、保留 `#mirror`）。**初次載入的所有區塊都結束後**才展開並捲到未對應區塊，並在該台確實排第一筆時高亮那一列 1.5 秒（`lf-focus-flash`，使用者要求減少動態時不淡出）；清單載入失敗（含 403）不捲動，顯示既有錯誤態。
- **批次改群組**：清單首欄勾選＋表頭全選，勾選跨頁／跨篩選保留
  （前端 `Map<hostId, hostDto>`，翻頁不清空，僅「清除選取」與套用成功清空）；已併入其他主機的列
  不給勾選。工具列「批次設定群組」開 modal：列出已勾主機＋現有群組徽章、模式單選（加入＝聯集、
  取代＝僅勾選的群組，取代且未勾任何群組時警告會變成未分組，套用前再確認一次；加入而未勾任何群組時不送出，提示「請至少勾選一個群組」）。三個批次視窗送出的對象都是開窗當下勾選的主機。
  `PUT api/admin/hosts/groups/batch`（`{hostIds, groupIds, mode}`）→ `HostAdminService.SetGroupsBatch`
  → `IHostStore.SetGroupsBatch` 一次 `Mutate` 完成整批（不逐台儲存），略過已併入的
  主機並回報；寫入單筆彙總 audit（不是逐台散列）。
- **NetIQ 匯入即時落盤**：掃描/勾選精靈送出後經 `POST api/admin/netiq/import`
  即時落盤，精靈在 §9.9a「匯入」分頁。落盤邏輯為
  Core 純函數 `NetiqImportApplier`（新增/更新/來源移除後重新啟用三態），供 Web 與批次共用同一份規則。
  **群組指派必填**：勾選主機所在的每個 /24 網段都要有一筆 `groupAssignments`，`mode` 只接受 `skip`（未分組）／`existing`／`new`；
  少一筆、省略或亂填 `mode` 都回 400（`validation_failed`）。先驗完全部才寫入：被拒絕時不寫主機、不建群組，同一個掃描結果補齊後可以再送。
  **一批掃描結果只套用一次**：匯入過之後重送相同內容，回上一次的結果、不再寫入（回應在半路遺失時瀏覽器會自動重送，使用者也會再按一次）；
  內容不同回 409「這批掃描結果已經匯入過，這次的修改沒有套用。要匯入其他主機，請重新掃描。」。匯入結果保留 30 分鐘，從匯入那一刻起算；先記住結果再寫匯入紀錄與稽核，紀錄寫不進去時重送仍拿得到原本的結果。
  群組、作業系統與分級只作用在本次新增的主機；`assignedGroupIds`／`assignedGroupNames` 也只含新增主機被放進的群組（既有與重新啟用主機原有的群組不在內，精靈據此授權）。
  掃描結果的主機帶兩個狀態：`merged`（已併入別台，不能匯入；匯入時忽略，全部勾選都是它時回「請至少勾選一台主機。」）、
  `inactive`（已登錄但目前停用，同時仍是 `exists`；匯入會重新啟用它）。
- **NetIQ 單筆登錄與啟停**：單筆登錄（`NetiqHostService.AddHost`）對**既有主機**，Sentinel 與角色描述省略（未選／空白）時沿用既有值，明確提供才覆寫
  （與批次登錄 `BulkAddHosts` 同一判定）；作業系統、分級、群組與負責人不動。原本停用的會重新啟用，批次結果以 `reactivated` 列出是哪幾台。
  已併入別台的主機不登錄：單筆回 400、批次列入 `skipped`，兩者同一句原因（併入哪一台、要先解除合併）；批次一台都沒登錄時，畫面用警告說明而不是「已新增 0 台」。
  主機啟停（`SetActive`）以既有主機的複本只改 `Active`：**停用時保留「來源已移除」標記**
  （仍是原屬某台已移除 Sentinel 的主機，掃描精靈據此認出），**人工重新啟用才清除**這個標記。
- **群組頁畫面層級（設計系統 v3）**：群組名稱是列的主體（`lf-text-title`）；主機群組列尾的「成員」按鈕（`opens: 'dialog'`）開成員視窗（群組名稱本身不可點）；
  群組編輯視窗的名稱未填、成員查找未填、移出後將未分組的提醒都用 `statusNote`（警告型），授權矩陣標題列不再重複「勾選＝…」（本文已有）。
  成員視窗兩個頁籤都是伺服器端分頁（每頁 50 台）：「目前成員」依 IP 數值排序（無 IP 排最後）、頁內依 /24 分組，勾選存在記憶體、跨頁保留並顯示「已選 N 台」；
  「加入成員」的預覽回 `MatchCount`／`InOtherGroupsCount`／`AlreadyInTargetCount` 與當頁候選，預設不勾，兩個動作——「加入勾選的 N 台」與
  「全部加入符合條件的 M 台」（M＝命中扣掉已在本群組；送 `allMatching`＋原條件，後端在同一次寫入內重新比對，預覽後才新增的符合主機也會加入）。
  加入與移出都在一次主機清單讀改寫內完成（`IHostStore.MutateBatch`），勾了「移出原群組」時已在本群組的主機也會被移出其他群組（兩種加入方式同一條規則，確認視窗會寫明）。
  回應 `AddedCount`＝新加入本群組的台數、`MovedFromOthersCount`＝原已在本群組、這次只被移出其他群組的台數；群組沒有變動的主機兩者都不計、不寫入。
  目前成員與加入預覽的請求都有序號守門（連點換頁或換群組時只畫最後一次結果），目前成員載入失敗顯示錯誤與重試，預覽失敗時清掉舊結果。
- **系統帶入的預設值**（`core/form-assist.js`）：站台網址＝目前網址含子路徑（localhost、IP 不帶）；通知收件人＝登入者自己的 email（`GET api/auth/me` 的 `email`）；
  AD 基準 DN 在使用者輸入 AD 伺服器時由第一台的完整網域名推算（三段以上；IP 與較短名稱不帶），精靈與設定頁相同；
  新增規則的 Id＝`custom-`＋來源與事件編號（重複加序號，手動改過就不再跟著變；以範本建立同樣避開重複）；
  新增 User 角色使用者群組時預設勾「加入派工池」，存檔後寫派工池開關，寫入失敗時群組保留並提示。帶入值標示「系統帶入，可修改」，按儲存才生效，已存值不覆蓋。
  郵件的 Port 與 TLS（精靈與設定頁）：勾了 TLS 而 Port 是 25 時提示「多數伺服器用 587」，按了才帶入。
  排程作業頁：AI 已設定而沒有任何背景補跑窗口時，提議接在排程第一個窗口之後、到下一次排程開始為止（空檔不到一小時不提議），按了才帶入、按儲存才生效。
  設定頁是整份一起送出：沒改過的帶入值只在它所在頁籤正在顯示時才寫入，從其他頁籤儲存時送原本的值。
- 群組：三頁籤——使用者群組（builtin admin/manager 鎖刪除與 role；**派工池**欄為切換開關、切換即存，
  內建群組 disabled，`PUT api/admin/groups/{id}/dispatch-pool`）、主機群組、
  **授權矩陣**（列=user 角色群組、欄=主機群組、勾選=授權）：首欄固定、群組名過長以省略號截斷（完整名稱在 title），欄標題帶該主機群組的啟用主機台數
  （`hostGroups[].hostCount`，Active 且未併入其他主機者；勾一格＝授權多少台）。
  同一列連點多格時回應可能亂序：每列各有請求序號，只套用該列最新請求的回應（較舊的成功仍出提示、較舊的失敗不觸發重新載入）；
  授權成功與派工池開關成功後重新取 `GET api/admin/host-groups` 重畫主機群組表，「看得到的派工池群組」數字隨之更新。
  **授權只有增減一種寫入形式**：`PUT api/admin/access/{userGroupId}` 收 `{ grant: [主機群組 id], revoke: [主機群組 id] }`，伺服器在 store 的單次讀改寫內以當下資料庫狀態套用，
  回 `{ grantedHostGroupIds }`（套用後該列的完整清單，前端以它重繪整列）。兩人改不同格互不影響；對同一格做相反操作時以後到的為準。
  同一個主機群組同時出現在 `grant` 與 `revoke`、或有不存在的主機群組（不檢查停用），回 `validation_failed` 且整筆不寫；`grant`、`revoke` 都沒提供（兩者皆為 null）同樣回 `validation_failed`、不會靜默當成不變；兩者都是空陣列回目前清單、不寫稽核。
  矩陣每勾或取消一格只送那一格的增或減，連續勾選的成功提示合併成一則並寫出實際變更（「已授權：機房18；已收回：機房19」）；送出失敗時提示並重新載入整張矩陣。群組編輯彈窗只送「開啟時與儲存時的差異」，沒有差異就不送。
  稽核逐筆寫 `access_grant`（「授權『{群組}』檢視主機群組：…」）與 `access_revoke`，一次請求可各寫一筆。
- 使用者清單的**接單**欄：「暫停接單」切換即存（`PUT api/admin/users/{id}/dispatch-paused`），
  暫停後自動派工不再派新單給此人，既有交辦單不受影響（§7.1「派工池與暫停接單」）。
  **停用帳號與暫停接單的回應帶進行中單數**：`POST api/admin/users` 回 `UserDto.ActiveWorkOrders`、`PUT …/dispatch-paused` 回 `{ activeWorkOrders }`
  （該處理人名下進行中的單，含暫停單）。畫面在停用（由啟用改為停用）或暫停接單且單數大於 0 時，以 warning toast 提示「名下還有 N 張進行中的交辦單」，
  附連結 `appUrl('/work-orders')?handlerId={id}&status=active`（已篩選的交辦總覽）；0 張不提示。
- API：`api/admin/users*`、`api/admin/hosts*`（分頁）、`api/admin/netiq/import`（即時落盤）、`api/admin/groups*`、`api/admin/access*`；`api/hosts?query=`／`?ids=`／`/groups`（§9.2）

### 9.8a `/admin/users/{id}` 使用者詳細（`Maintain`）

自使用者清單點列進入，回答「這個人是誰、看得到什麼、
手上有什麼、被交辦過什麼」。**與 §9.4a 處理人工作頁刻意分開**：那頁開放本人與具 Assign／ViewAll 者、資料以
**檢視者**的可見範圍過濾；本頁的可見主機與上次登入以**被查看者**為準，是管理視角資訊，
兩者混在同一頁會讓「這頁的資料以誰的範圍過濾」變成兩套規則疊在一起。頁首卡右側有連往工作頁的「開啟工作頁」。

- **頁首卡**（`lf-entity-head`，不另設頁首）：顯示名稱(帳號)為主標，狀態與所屬群組（含角色，停用群組加刪除線）同一列，
  Email／**上次登入**（§6.2）／**能力**（含負責人隱含能力，§7.1——「他為什麼能標記處理狀態」在這裡看得到答案）收成一行 `metaLine`。能力名稱與使用者編輯視窗共用同一張中文對照表（`UserGroupPreviewService.CapabilityTexts`）。
  停用帳號顯示為無能力且可見主機為空（登入本來就進不來，列出能力是誤導），
  但交辦紀錄照常保留（歷史事實）。
- **KPI**：可見主機／進行中案件／已結案案件／逾期（案件＝交辦單成員，§9.4b）。
- **工作負載的範圍提醒**：工作負載以檢視者的可見範圍計算，KPI 卡與「處理中項目」只在檢視者沒有 `ViewAll` 時標「可能不完整」。
- **可見主機**：`GetGroupVisibleHostIdsFor` ∪ `GetOwnedHostIdsFor`，每列標「可見來源」——
  **群組授權**與**負責人**兩顆獨立徽章（可同時成立，§7.1）。列點擊到主機詳情。欄序為主機／IP／作業系統／可見來源／群組：短值欄收緊，群組放最後當吸收欄（DESIGN-SYSTEM §8.4a）。
- **處理中／已處理項目**：工作負載直接打既有 `GET api/handlers/{id}/workload?includeResolvedDays=true&unresolvedOnly=true`（兩張表各自分頁），
  **不重複第二套投影規則**；未結案風險日以 `open`／`in_progress`／`escalated` 判定，由後端在每個日項目回 `isUnresolved`
  （`HandlingStatuses.Unresolved`，不是「不是 resolved 就算未結案」——結案有四種狀態），前端不另維護一份集合。
- **被指派歷程**：以 `IssueCase` 為事實來源（建案時間／交辦者／主機／問題／目前狀態／涵蓋區間），
  新到舊。**刻意不用稽核表反查**：稽核有保留天數且要比對 detail JSON，案件本身就是指派的第一手紀錄。
  誠實邊界：案件只保存**目前**處理人，被改派走的案件不再出現於此（那次改派記在該主機的
  處理歷程 `case_reassign`）。前端分頁，每頁 20 筆。案件屬於交辦單時多一欄「所屬交辦單」（`#單號` 連到 §9.4b 詳情，沒有值時整欄不顯示）。
- API：`GET api/admin/users/{id}/detail`（基本資料＋群組＋能力＋可見主機數 `VisibleHostCount`＋被指派歷程）；可見主機清單走 `GET api/admin/users/{id}/visible-hosts?page=&pageSize=`（依主機名排序、伺服器端分頁，每頁 20 台，含可見來源）
  ＋前端另打 `api/handlers/{id}/workload`。

### 9.9 `/admin/imports` 資料匯入（`Maintain`）
**畫面層級（設計系統 v3）**：上傳預覽失敗與套用完成的結果顯示在上傳欄位下方（`statusNote`，失敗 `role="alert"`）；預覽的「請確認以下事項」與自動建立帳號提醒也是 `statusNote`（警告／資訊型）；
預覽統計只有「錯誤」筆數用 `lf-text-alert`；匯入紀錄的說明是 `?` 按鈕（`.lf-help`），不是可聚焦的 `span`。
**§2a本頁收斂為單一卡片「負責人」**：使用者／主機／
群組授權三種 CSV 連同 Importer、範本與測試**整組退役**（主機的主要來源是 NetIQ 掃描匯入）。
`ImportKind` 保留那三個列舉值——歷次匯入紀錄存的是字串 Kind，拿掉會讓過去的紀錄失去顯示名稱，
而匯入紀錄是稽核性質的歷史事實；未註冊的 Kind 由 `ImportService.Resolve` 回
「不支援的匯入類型」（舊網址打進來是可讀的 400，不是 500）。替代動線：

| 退役的 | 替代 |
|---|---|
| users.csv | 使用者頁「一次新增多筆」＋ owners.csv 自動建帳號 |
| hosts.csv | NetIQ 掃描匯入（§9.9a）／批次自動 Touch 登錄＋主機頁批次設定群組 |
| group_access.csv | 群組頁「授權矩陣」 |

**已知損失**：本機主機失去「第一次分析前預先建檔＋分組」的批次途徑，上線初期要等第一晚批次
Touch 之後再用主機頁批次分組。兩千台情境主力是 NetIQ 掃描匯入，本機主機量少，接受。

- 單一卡片（負責人）：範本下載、格式說明表、上傳 → 預覽（摘要＋逐列動作/錯誤）→ 套用 → 結果；
  歷次匯入紀錄清單（**含全部來源**，CSV 與 NetIQ 掃描匯入、含已退役類型的歷史列）。
- API：`GET api/imports/{kind}/template`（回 CSV 檔，UTF-8 BOM）、
  `POST api/imports/{kind}/preview`（multipart 上傳，回逐列判定，**不寫入**）、
  `POST api/imports/{kind}/apply`（帶 preview 回傳的 token 套用，防止「預覽 A 檔套用 B 檔」）、
  `GET api/imports/logs`
- owners.csv：一台主機多列＝多位負責人，檔案中出現的主機**負責人整組取代**；帳號不存在
  **自動建立**（User 角色、無群組，AD 登入時補齊其他資訊）。預覽的提醒文字自「負責人不會
  自動取得檢視權限」**改寫**為「套用後負責人會自動取得檢視權與處理狀態維護權限；已在線上的
  使用者在下一次請求會取得處理權限（檢視範圍即時生效）」——§2b 起負責人本身即授權路徑與
  能力來源（§7.1），留著舊警告會讓管理員以為還要去授權矩陣補一刀。
- **將自動建立的帳號醒目標示**（M3）：owners.csv 預覽中，帳號不存在、套用時會自動建立的，以 warning 色提示「套用時將自動建立 N 個使用者帳號：…」並說明建立後啟用、不屬於任何群組、請確認沒有拼錯；沒有要建立的帳號時預覽不多任何東西。
- **NetIQ 掃描匯入已搬離本頁**：見 §9.9a 的「匯入」分頁。

### 9.9a `/admin/netiq` NetIQ 維護（`Maintain`）
- Sentinel 管理集中於本頁：Sentinel 清單（名稱/連線位址/**作業系統**/探索帳密狀態/
  主機數/啟用狀態）＋新增／編輯（簡易表單，不含掃描）／停用（不取數，主機不動）／刪除
  （轄下主機停用並標記「來源已移除」）。
- **作業系統**（`Sentinel.Os`）：這台 Sentinel 轄下主機的作業系統（`windows`／`linux`，
  預設 windows）——此環境 Windows／Linux 的 NetIQ 已完全拆分成不同 Sentinel，同一台不混平台，
  故 OS 判別的正確層級是 Sentinel 而非逐事件猜測（見 docs/LINUX-RULES.md「主機 OS 標記」段）。
  掃描匯入精靈以此值預填整批 OS（可改，當混合環境的逃生門）。
- **測試連線**（編輯/新增 modal 內按鈕）：用表單目前輸入的網址／帳密（密碼留空＝
  沿用這台既有密碼）呼叫 `SentinelClient` 只做認證不建查詢工作，就地顯示成功（含耗時）或失敗
  原因；帳密僅過境不落地、不記稽核（唯讀操作）。
- **以 ESM 事件來源目錄探索**（`Sentinel.UseEsmDirectory`，**預設關閉**，
  編輯/新增 modal 內）：開啟後探索改打 `/SentinelRESTServices/objects/eventsource`——
  那是**已註冊主機的完整清單**，包含目前沒有事件回報的主機（事件掃描原理上看不到那些）。
  但多數環境的探索帳號沒有 ESM 讀取權限（本環境即 401/403），且**回應格式因此無法在本環境
  驗證**，所以刻意做成 per-Sentinel 的手動開關而不是自動嘗試——自動信任沒驗證過的解析，
  錯了會讓主機清單靜默變形。form-text 要求「開啟前先到『診斷』分頁執行一次診斷」，
  把驗證閘門放在人的流程裡。取不到或格式不符時自動改用事件掃描並在掃描結果顯示警告
  （警告文字要說得出下一步：關開關、要權限、或回報輸出以定案格式）。
  設計與退路詳見 docs/NETIQ-API-REFERENCE.md §3.5。
- **節流參數收合**：`/admin/netiq` 的節流間隔、筆數、逾時、重試、回望天數與兩個平行度收在「進階」揭露（預設收合）；憑證設定與其下的勾選項在收合區外。
  網址錨點指向收合區欄位（如 `#opt-page-size`）或該區欄位驗證失敗時自動展開並聚焦。
- **連線與節流參數讀到才能儲存**：「儲存」起始停用，讀到目前的設定才啟用；讀取失敗時欄位上方顯示「載入失敗」與「重試」。空白的表單存下去會清掉信任的憑證指紋。指紋欄常駐只寫「套用於全部 Sentinel，一行一個」，分隔方式與取得方式在欄位旁的「?」。
- **連線與節流參數**：`QueryDelayMs`／`PageSize`／`MaxResultsPerJob`／`TimeoutSeconds`／
  `RetryCount`／`AllowInvalidCertificates`，套用於全部 Sentinel（`SentinelClient` 查詢行為），
  另有「每台主機每次執行最多回補幾天」（`BackfillDays`，預設 1＝只查前一天，範圍 1–365，實際上限夾在歷史資料保留天數；首次與非首次一律套用同一值，缺漏日不自動自癒）、
  「單台 Sentinel 內同時開幾條批次查詢」（`MaxParallelQueriesPerServer`，預設 1＝完全依序，後端 `[Range(1, NetiqOptions.MaxParallelQueriesPerServerLimit)]` 上限 4，
  與 `MaxParallelServers` 的乘積決定夜間分析的 DB 連線池上限，細節見 [NETIQ-API-REFERENCE.md](NETIQ-API-REFERENCE.md) §6、§7）與
  「同時處理幾台 Sentinel」（`MaxParallelServers`，1＝完全依序處理）——
  **上限收斂為 3**：表單 `max="3"`＋後端
  `[Range(1, NetiqOptions.MaxParallelServersLimit)]` 雙重把關，避免無上限地並行對多台
  Sentinel 開查詢造成 server 端負擔失控；既有存值超過上限時讀取自動夾住（不擋存檔，
  只在下次讀取時靜默收斂並記錄），不需要遷移。
  appsettings.json 沒有 `NetIq` 區段：全新環境直接在本頁新增 Sentinel。
- **詢問 AI 現場取數開關**（`ChatLiveFetchEnabled`，
  **預設關閉**）：與其餘節流參數同一個表單區塊，form-text 說明開啟後風險日詳情頁「詢問 AI」
  首輪會對 Sentinel 發即時查詢，請評估白天查詢負載（行為詳見 §9.3 詢問 AI 對話區塊一節）。
  此即時查詢為 **fallback**：對話先查風險 log 暫存（不受本開關影響），
  查無才用到本開關控制的即時查詢。
- **NetIQ 取數的查詢對象限制**：只有位址是合法 IPv4、且 `Os` 標記為 `windows`／`linux` 的主機會被查詢；位址不是 IPv4 或作業系統標記無法辨識的主機，
  逐台印警告（執行詳情與本趟警告）、標記該趟未完整、不查詢，也不進進度分母（機制見 [NETIQ-API-REFERENCE.md](NETIQ-API-REFERENCE.md) §5）。
- **離線示範資料開關**（`UseOfflineDemoData`，**預設關閉＝真實連線**）：
  appsettings 沒有 `Netiq:DiscoveryClient`，由本開關決定。
  開關**僅非 Production 顯示**（DTO 的 `CanUseOfflineDemo`）；三道保險擋正式環境——前端不顯示、
  `NetiqOptionsService.Update` 在 Production 拒絕開啟並強制關閉、DI 選型
  （`UseStubNetiqClient(isProduction, flag)`）在 Production 一律真連線。開啟時頁面常駐警示徽章，
  掃描精靈結果的 `Warnings` 也顯著標示「示範資料」（誤認 bug 的既有防線）。
- **頁面分頁化**：
  現為 **「設定｜匯入｜診斷」三分頁**（沿用 `bindTabs` 頁籤模式）——Sentinel 清單與連線
  節流參數在「設定」。
- **「匯入」分頁**：掃描匯入和 Sentinel 設定放在同一頁
  ——兩者是同一件事的兩半，分在兩頁會讓「補完探索帳密之後要去哪裡掃」
  變成一段要記住的路徑。內容：選一台已設定探索帳密的 Sentinel ＋輸入網段 → 掃描精靈；
  下方另有只列 `Netiq` 來源的匯入紀錄（完整紀錄仍在 §9.9）。
  前端是獨立模組 `pages/netiq-import-wizard.js`，
  由 `netiq.js` 呼叫 `initNetiqImportTab()` 掛載；掃描下拉的資料**由 `netiq.js` 已取回的
  Sentinel 清單傳入**（`refreshScanPicker(sentinels)`），不各自再查一次——同頁兩個分頁
  各打一次同一支 API 是白費往返，而剛補完帳密的 Sentinel 也必須立刻出現在下拉裡。
- **精靈主機清單排版**：modal 改 `modal-xl`＋`modal-dialog-scrollable`；每個網段內的
  主機改多欄 CSS grid（避免一台一列直排，網段常有數十台要捲很久）；單一網段主機數超過 20 台
  預設收合（summary 上的計數維持可判斷）；加「全選新主機／全不選」快捷（前者＝恢復預設勾選狀態：
  新主機與「停用（來源已移除）」的勾、既有使用中主機不勾，不是無條件全選）。整列是勾選框的標籤，點名稱也能勾。
  已併入別台的主機標「已併入」、不能勾，要分開使用先到主機清單解除合併；停用中的既有主機標「停用中」、預設不勾，
  勾到時頁尾提示寫出有幾台匯入後會重新啟用。兩者的台數都寫在網段摘要。
- **精靈群組步驟**：沒有任何主機群組時預設「建立新群組」並帶入網段（同名群組沿用既有的）；已有群組時不預選、每個網段必須選一個，「未分組」仍可選。
  同一步可勾選哪些使用者群組看得到（只列啟用中、靠授權才看得到主機的群組，不預先勾選）。
  - 只作用在新主機：沒有勾到新主機的網段寫「只有既有主機，群組不變」、不放選單，送出時帶 `skip`；一台新主機都沒勾時，作業系統、分級與授權都不顯示。
  - 授權矩陣（`GET api/admin/access`）同一次精靈只讀一次。網段列畫好之前主按鈕停用；讀取失敗顯示「載入失敗」與「重試」，主按鈕維持停用。
    來回切步驟保留已選的群組、已填的名稱與授權勾選，重新開精靈才清空；上一輪晚到的結果（不論成敗）不畫進重開的精靈。
  - 「下一步」與「完成匯入」是同一顆按鈕，連按兩下只算一下。按鈕停用、換掉或藏起來時焦點放到視窗本身，按 Esc 才有反應。
- **精靈送出與完成**：
  - 送出中「上一步」停用、「取消」改寫「關閉」。關閉不取消匯入，所以不問要不要放棄（這段時間視窗標 `data-lf-guard="off"`），
    關掉時以通知說明匯入還在進行；這時另開掃描會被擋下。
  - 伺服器明確拒絕（4xx）時寫「這次沒有匯入：原因」、停留 12 秒；視窗還開著時輸入都在，可以再送一次。
    只說「這次」：同一批先前有一次沒收到結果時，那一次可能已經匯完（改過內容再送回 409、掃描結果已清掉回 400），授權則確定還沒做，有勾使用者群組就另寫還沒有授權。
    其他情形（斷線、5xx、回應傳到一半）主機可能已經匯完，不說失敗，改寫「沒有收到匯入結果，主機可能已經匯入。」並重新載入匯入紀錄：
    視窗還開著就請使用者再按一次「完成匯入」（重送相同內容拿到上一次的結果，授權接著送），持續失敗請聯絡系統管理員；已經關掉就請他重新掃描確認，有勾使用者群組時另寫還沒有授權。
  - 匯入成功後對每個勾選的使用者群組送 `PUT api/admin/access/{userGroupId}`，只帶 `grant`（匯入結果的 `assignedGroupIds`），既有授權不變。
    授權由這一頁接著送出，中途離開頁面就不會送。
  - 完成畫面只留「關閉」，照實際結果寫授權了哪些主機群組（`assignedGroupNames`）、哪些使用者群組沒有授權與原因。
    下一步的連結：新增的主機都沒有分組時開群組頁的「主機群組」頁籤（`#host-groups`），其他情形開授權矩陣（`#access`）。
  - 勾了授權卻沒做到（授權失敗，或新增的主機都沒有分組）時，通知寫「已匯入，但授權未完成」、附同一個連結、停留 12 秒，匯入本身不受影響；
    沒有新增主機不算沒做到，通知是一般的「已匯入 N 台」。
- **網段範圍掃描**：掃描前必須輸入要掃描的網段前綴（如 `192.168.0`）或
  CIDR（`/16`／`/24`），前端在呼叫 API 前先擋空白輸入（掃描列下方就地 `statusNote` 警告）；後端
  `SentinelQueryBuilder.NormalizeSubnetPrefix` 再次驗證（拒絕單段「等同全站」與完整 4 段單一 IP）。
  掃描機制採**涵蓋保證**設計（完整說明見 [NETIQ-API-REFERENCE.md](NETIQ-API-REFERENCE.md) §3.4）：
  結果只有「完整／顯性警告不完整／顯性失敗」三種，不會靜默漏掉安靜主機。重掃時該
  Sentinel×網段的已登錄主機在 server 端直接排除（無新機的重掃趨近免費；已登錄清單不設全域總數上限，只依分段過濾），由 Service 合成回清單
  （`Exists=true`、名稱取 `DisplayName`），精靈畫面分組不變。精靈的網段勾選面板上方顯示
  `CoverageNote`（涵蓋語意說明）與 `Warnings`（超出掃描能力／排除語法未生效／頻道覆蓋疑慮等，
  每則都說得出下一步動作）。
  掃描時已知的真實機器名（Sentinel `sn` 欄位眾數）在匯入當下就寫入新主機的
  `DisplayName`，不用等夜間批次回填；既有主機（含來源移除後重新啟用的主機）的 `DisplayName` 一律不動。
- **掃描是背景工作（不是同步請求）**：`POST api/admin/netiq/scan` 立即回
  `{ jobId, status:"running" }`；前端每 2 秒輪詢 `GET api/admin/netiq/scan/{jobId}`
  （回 `status`＝running／completed／failed／canceled，另有 `serverName`／`subnetPrefix`（續看前比對是否同一台）、`stage` 進度文字、
  `hostsFound` 即時台數、完成時 `result`、失敗時 `error`），並提供
  `POST api/admin/netiq/scan/{jobId}/cancel` 取消。**沒有同步掃描端點。**
  - 背景執行的理由：一輪翻頁最多 50 頁、實測約 85 秒，互動請求的秒級預算容不下
    殘差輪掃——背景工作的總預算是 900 秒。
  - **全站同時只允許一個進行中的掃描**（再啟動回「已有掃描進行中」的驗證錯誤）。
  - 工作狀態**只存在行程內記憶體**，站台重啟即消失（前端顯示「工作不存在或已逾期」
    並允許重新掃描）——掃描可重跑，刻意不引入持久化。
  - 精靈關閉時**只停輪詢、保留工作識別**；重開時若該工作仍在進行中**且屬同一台 Sentinel**
    則續看（不同台顯示提示、不接手——舊結果配上新選 Sentinel 的 OS 預設值匯入會錯配），
    已結束的舊工作則放掉識別、照常啟動新掃描。不保留識別的話，背景工作還在跑而重開精靈
    會啟動新掃描並吃到「已有掃描進行中」，使用者被鎖到工作自然結束為止。
  - **輪詢的停止規則**：只有後端明確回「掃描工作不存在或已逾期」（實為 HTTP 400＋`validation_failed`，相容 404／`not_found`）才放棄工作並關閉精靈；
    其他錯誤（網路、5xx、逾時）不放棄工作，連續失敗 3 次才停止輪詢、關閉精靈並提示「暫時無法取得掃描進度，請稍後重新開啟精靈」，成功一次即歸零。
    連續失敗收尾時保留工作識別，重開精靈走上述接續路徑。
- **掃描粒度下拉**（`scan-granularity-select`，請求欄位 `granularity`）：
  `24`＝每段 254 台（預設）／`26`＝每段 62 台（最細）。網段事件量大時選較細的粒度
  可避免安靜主機被吵雜主機擠掉，代價是掃描時間變長。無法解析或缺席一律當 `/24`。
  機制與「為什麼沒有 /25」見 [NETIQ-API-REFERENCE.md](NETIQ-API-REFERENCE.md) §3.4。
- **併發下拉**（`scan-concurrency-select`，請求欄位 `concurrency`，`[Range(1,3)]`）：
  `1`＝單一查詢（預設，等同依序）／`2`／`3`。分段掃描的平行度，每一條併發是一個獨立的
  `SentinelClient`（各自 SAML 登入、各自的節流間隔），因此開 3 條對這台 Sentinel 的請求
  速率是 3 倍——上限收斂在 `SentinelRestDirectoryClient.MaxScanConcurrency`，理由同
  `NetiqOptions.MaxParallelQueriesPerServerLimit`：Sentinel 不是本系統獨佔的資源。
  **每次掃描自選，不落地成系統設定**。展開後只有一個分段時併發沒有作用（畫面提示已明說）。
  掃描總預算（`BackgroundTotalBudgetSeconds`）不隨併發放寬——併發買到的是「同樣時間內掃完
  更多段」。各段結果依**分段原順序**合併，與完成先後無關；主機清單與「掃了但沒掃乾淨」
  只採計跑完的段（沒跑完的段會被列進「未掃描的網段」，同時又貢獻半套清單會自相矛盾），
  但**警告一律保留**——段中途被預算中斷，它先前產生的涵蓋警告仍然成立。
  預算用盡時的「未掃描網段」以集合差集計算，不是「前 N 段之後」。
  兩個下拉的寬度依選項內容自動撐開（`width:auto`），不寫死上限。
- **主機名稱 tooltip 掛在整列**：`title` 掛在整列 `wizardHostRow` 的容器元素，滑到 checkbox 旁的
  空白處也看得到完整「IP＋主機名稱」（「停用（來源已移除）」徽章自己的 `title` 仍優先顯示，DOM 就近比對是
  瀏覽器標準行為）。
- **「診斷」分頁（NetIQ API probe Web 化，承接 `--netiq-probe`）**：選一台已設定的 Sentinel、
  選填 Windows／Linux 樣本 IP（對應原 `--sample-ip`／`--sample-linux-ip`）→ 執行 13 步驗證查詢
  （欄位對應／dt 邊界／分頁效能／IP 批次上限／頻道覆蓋等，是 Linux Sentinel 接入 P3 閘門的
  載具）。查詢邏輯拆 Core 純服務 `NetiqProbeRunner`；Web 是唯一的入口，輸出是可直接
  複製貼回對話定案欄位的純文字。長耗時操作走「觸發→背景執行→
  輪詢」（`NetiqProbeRunState` 自成一個併發 1 的 probe gate，**不與排程/手動分析共用**——
  probe 是小規模診斷查詢，不該被夜間分析互斥擋住）；輸出即時累積到唯讀 textarea＋「複製」鈕。
  需 `Maintain`、寫稽核 `netiq_probe_run`（帳密未設定的 Sentinel 拒絕啟動）。
  **Linux 深掘擴充**：步驟 8（Linux 主機樣本）
  樣本數 3→10，命中時追加「欄位名聯集」彙總行；新增 8b（同批樣本的 `msg` 全文另行傾印，
  不截斷，供規則的訊息子字串校正）、8c（`sp` 查詢行為實證：term／大小寫／前綴萬用字元）、
  8d（`sev` 0~5 分佈逐值 found，另取 `sev:2`／`sev:[3 TO 5]` 樣本 msg 全文）、8e（內建規則 program
  量級，清單現取自規則表不硬編）、8f（`sshd` 近 7 天樣本 msg 全文，查無時退路 `msg:sshd`）、
  8g（`msg` 片語查詢行為實證＋暴力破解樣本抽取）——
  7 個新段落一律掛在「有填 Linux 樣本 IP」同一個開關下，未填時各印一行「略過」，
  不稀釋純 Windows 環境的既有 13 步輸出（逐字不變，契約不破）。
- API：`GET/POST api/admin/sentinels`、`DELETE api/admin/sentinels/{id}`、`PUT api/admin/sentinels/{id}/active`
  （既有，UI 搬遷不動端點）、`GET/PUT api/admin/netiq/options`、`POST api/admin/sentinels/test-connection`
  （新增）、`GET api/admin/netiq/probe/status`＋`POST api/admin/netiq/probe/start`（診斷分頁）、
  `POST api/admin/netiq/probe/metadata/start`（診斷分頁的「欄位形狀探測」，`Maintain`、寫稽核 `netiq_probe_run`；與一般診斷共用探測執行閘門，
  只送一個近 1 小時、最多 3 筆事件的查詢，報告只列欄位名稱與形狀、不含任何值，30 秒期限；細節見 [NETIQ-API-REFERENCE.md](NETIQ-API-REFERENCE.md) §8）

### 9.9b `/admin/settings` 系統設定（`Maintain`）

- **畫面層級（設計系統 v3）**：整頁回饋走 `statusNote`——驗證擋下、欄位填回預設、儲存成功都顯示在常駐儲存列旁（`#settings-save-status`，不論目前頁籤都看得到）；
  AD 測試與測試寄信的結果、缺欄位提示顯示在各自的測試按鈕下方，「確認並靜音」缺日期顯示在該卡內。常駐說明改 `lf-text-meta`，層級／嚴重度切換鈕經 `button()`；
  表單標籤一律是 `form-label`（標籤在欄位上方，各寬度一致）。離開頁面的未儲存提醒仍是瀏覽器原生 `beforeunload`，量測工具以派送事件斷言它已掛上。
- **頁籤化**：設定項目多且長，
  九個頁籤（層級與顯示／分析參數／**派工**／AI 服務／AD 驗證／郵件通知／資料保留／**資源守門**／外觀——外觀固定放最後；預設落在第一個）由頂部 `<ul class="nav nav-tabs" id="settings-tabs">` 切換
  （沿用規則頁既有的 `ui.js` `bindTabs` 頁籤模式，由 Bootstrap Tab 外掛提供角色與方向鍵；非作用中頁籤需在初始 HTML 就帶
  `d-none`——`bindTabs` 只在切換時更新面板顯示，不會處理初始狀態）。**單一 form 不拆**：後端仍是整份
  `PUT api/admin/settings` 更新，頁籤只是顯示分區，避免半套儲存語意。**儲存鈕列常駐視窗下方**
  （`.lf-settings-footer`，`position: sticky; bottom: 0`），任何頁籤／捲動位置都看得到，不必
  捲到頁尾。表單本身有 `novalidate`，`required`/`min`/`max` 不會攔截原生送出——既有的 JS 層
  驗證（保留天數大小關係、AD 伺服器必填）在顯示訊息前先切到欄位所在頁籤
  （`activateTabForElement`），避免「錯誤欄位在隱藏頁籤裡看不到」。頁籤 `<ul>` 刻意放在
  `<form>` **外面**：點頁籤的 click 事件不會冒泡進表單，不會誤觸 `trackUnsaved` 的未儲存提醒。
  **資源守門**頁籤：八個 `PrtgResourceGuard*` 欄位、「預覽」與「自動偵測並填入」；清單是夜間自動偵測結果時，清單上方顯示「自動偵測 yyyy-MM-dd」（預覽回傳 `autoDetectedAt`，PRTG-SPEC §12）。
- **系統健康頁**（`/admin/health`，側欄「系統」群組，`Maintain`；`pages/health.js`）：沒有可儲存的欄位。指向 `/admin/settings#health` 的舊連結由設定頁轉到本頁（`appUrl`）。各卡片是預設收合的 `<details class="lf-card">`（標頭即 `summary`）：整體狀態原因的 `key` 在該卡 `data-health-alert` 內才展開（`openAlertedCards`），重新載入只展開不收合，使用者自己展開的保持原樣；`#dispatch-readiness` 進站展開派工就緒卡（設定頁「派工」頁籤與初始設定精靈用它）；記憶體卡的快取統計另收在卡內 `details`。整體資料讀取失敗時，錯誤與重試顯示在頂端整體狀態的位置。頂端是整體狀態（`#health-overall`），其下顯示「PRTG 快照」、「站台連續性」、「排程資料新鮮度」、「記憶體」、「慢查詢」、「背景工作」、「登入暫停」與「初始設定」。
  **站台連續性卡**（`#health-site-continuity`、`#health-site-continuity-events`，`data-health-alert="siteDowntime"`；資料 `HealthDetailDto.SiteContinuity`）：目前行程的啟動時刻與最近心跳，下方以表格列近 30 天的停機時段（起訖、分鐘）與環境變更（主機名稱、時區），沒有時顯示「近 30 天沒有停機或環境變更」。
  來源是 `SiteContinuityHostedService`：每 5 分鐘與站台停止時各寫一次心跳（blob `site_continuity`，DB-SPEC），兩次心跳間隔超過 15 分鐘記一筆停機（第一次啟用不記、時鐘倒退不記，間隔以 UTC 計算、日光節約時間切換不誤判）；主機名稱或時區與上次不同記一筆環境變更（同一時區的 Windows 與 IANA 識別碼視為相同）。
  主機名稱改變（資料庫搬到另一台）時兩台之間的空白不記停機，只在環境變更的說明附上前一台的最後心跳——那是搬移空窗，不是這個站台停機；事件保留 30 天、至多 200 筆。寫入失敗只記錄。
  近 24 小時停機合計達 30 分鐘（`SiteContinuity.AlertMinutes`）併入整體狀態原因 `siteDowntime`，文字說明停了多久、PRTG 資料會在之後的取數自動補齊、非預期時檢查應用程式集區常駐設定與主機睡眠設定；超過 24 小時自然消失，不提供手動關閉。
  **站台主機讀不到 Security 記錄檔**（原因 `securityLog`）：判定只在 `LocalSecurityLogCheck`，健康頁與執行總表（§9.10）共用，依據是分析紀錄的 `SecurityLogAvailable`。只算站台是 Windows、紀錄屬於站台自己這台主機、來源是本機直讀的主機日；NetIQ 與只有 PRTG 結果的主機日不算。
  健康頁只看近 30 天內（`LookbackDays`）最新的一個本機資料日，那天讀得到就沒有這一項；關掉「分析本機主機」或停用站台主機後就消失。說明放在「排程資料新鮮度」卡最上面，不另立卡片；文字寫出要做的事（把執行站台的帳號加入「Event Log Readers」群組、重新啟動站台服務，IIS 為應用程式集區），也寫出下次分析讀得到後提醒才會消失。
  **派工就緒卡**（`DispatchReadinessService`，`data-health-alert`，頂端整體狀態之下）：逐項列出八種「靜默失效」的狀態——通過／不通過、影響的數量與名單、修正連結：主機都有群組（`/admin/hosts`）、主機群組都有派工池看得到（`/admin/groups`；派工池沒有可接單成員時這項標為略過並說明先處理下一項）、
  有可接單的派工池、自動派工已開啟（`/admin/settings#dispatch`）、AI 執行窗口已設定（`/runs#settings`）、排程已啟用（`/runs#settings`）、管理員有可用的 email、派工池成員都有可用的 email（後兩項只在郵件通知開啟時列入）。
  每一項重用既有判定：派工池與可見範圍用派工候選人快照、派不出去的原因碼與待派試跑同一份、AI 窗口與排程用排程同一份；不寫第二份可見範圍或派工資格規則。「主機群組沒授權給派工池」以啟用且有啟用主機的群組計，空群組不算。
  不通過的項目要不要併入整體狀態原因（`dispatchReadiness`，每項一句「派工就緒：…」），由 `DispatchReadinessService` 逐項標明（`AffectsHealth`），`HealthService` 只讀這個旗標：主機都有群組、主機群組都有派工池看得到、有可接單的派工池、派工池成員都有可用的 email 四項在自動派工開啟時才併入（關閉時夜間派工用不到派工池）；自動派工已開啟、排程已啟用不併入（可能是刻意關掉的）；AI 執行窗口已設定、管理員有可用的 email 一律併入。
  卡片照列全部項目與修正連結，有不通過的項目就自動展開。摘要有三種：自動派工開著時「有 N 項會讓派工靜默失效，請逐項處理」；沒開、另有不通過的項目時「自動派工沒有開；下面另外還有 N 項未通過」；沒開、只有這一項不通過時「自動派工沒有開，夜間不會自動派單」。自動派工預設關閉，所以全新站台不會因為派工池還沒設好就顯示需要注意，還沒設好的項目由這張卡與初始設定精靈提示。初始設定精靈最後有一張「確認派工就緒」導向卡連到這裡（不計入精靈進度）。
  **AI 連線失敗**也是一個原因（`aiUnreachable`）：AI 已設定、上次探測連不上或回應格式不相容才算（沒設定是合法的統計模式，沒探測過也不算），文字指向「設定 > AI 服務」確認位址後測試連線。
  **整體狀態只有一份判定**：`HealthAttention.Evaluate`（`Services/HealthAttention.cs`）收 `HealthService.GetDetail` 已讀到的事實，回傳原因清單（每項 `key` 加一句中文 `text`）；清單為空＝`ok`，否則 `degraded`（資料庫連不上時最小 DTO 為 `down`，原因 `storage`）。
  `GET api/health/detail` 的 `status` 與 `statusReasons` 都來自這裡，不另算。原因種類（`HealthAttentionKeys`）：`storage` 資料庫連不上、`slowQueries` 慢操作占比過高、`firstSeen` 首見日合併連續失敗、`freshness` 排程資料過期且未確認靜音、`prtgSnapshot` PRTG 快照警示（停止、超過 6 小時沒有成功取樣、取樣不足，docs/PRTG-SPEC.md §3b）、`siteDowntime` 站台近 24 小時停機合計達 30 分鐘、`securityLog` 站台主機最近一個本機資料日讀不到 Security 記錄檔、`memory` 記憶體接近上限、
  `crypto` 金鑰不符或有密文解不開、`migration` 遷移卡死（處理狀態或權限異動遷移尚未完成，且有失敗訊息或開始後超過 30 分鐘）、`prtgFreshness` PRTG 擷取新鮮度可疑（`PrtgFreshnessStore.IsSuspicious`，狀態變更不參與，docs/PRTG-SPEC.md §3）、`hostDayRecovery` 主機日恢復有需要人看的列、`lastRun` 最近一趟分析失敗（站台啟動後的最近一趟，行程記憶）、
  `mailSuspended` 郵件收件人因連續寄送失敗被暫停、`retention` 最近一次保留清除有段失敗（`retention_state` blob 的 `lastFailedSegments`，一趟全部成功才清掉）、`prtgSensorsEmpty`／`prtgDevicesPurged` 最近一次 PRTG 同步結果的兩種警告（PRTG-SPEC §3c；PRTG 未啟用時不計）、`certificateTrust` PRTG 或 Sentinel 開了忽略憑證錯誤卻沒填信任指紋（PRTG 未啟用時不計）、`outboxDropped` 交辦通知佇列超過 2 萬筆而丟棄了最舊的待寄項目（`WorkOrderOutboxDropStore` 記錄近期丟棄筆數與最近一次時間，最近一次距今超過 7 天就消失；佇列未滿時不出現，丟棄當下另記一筆警告）。
  頂端顯示：正常時只有一則「系統狀態正常」（`statusNote` success），不顯示原因清單；需要注意時一則 warning `statusNote`「系統需要注意（N 項）」加每項一行（`lf-list-row`，`data-reason-key`，文字走 `textContent`）；`down` 為 error 型。
  健康頁每張卡片以 `data-health-alert` 宣告它的警示對應哪些原因種類（`none`＝不出現警示樣式），`HealthAttentionGuardTests` 比對這份宣告與 `HealthAttentionKeys`：新增會亮警示的卡片必須併進清單。
  **導覽健康告示**（`layout.js` 的 `loadHealthBanner`）：只有具 Maintain 或 DevMonitor 能力的人進頁查一次、不輪詢，其他角色不發請求；並行讀 `GET api/health/freshness` 與 `GET api/health/attention`（`Maintain`／`DevMonitor` 任一，回 `status` 與 `reasons`，與 detail 同一份判定；結果在行程內快取 30 秒，內容是全站狀態、與呼叫者無關），各自失敗當作沒有。
  排程資料過期且未確認時顯示排程過期那一條；`attention` 狀態不是 `ok` 時在告示內附原因清單，收在「看 N 項原因」揭露鈕後（`freshness` 這一項由排程過期那一條說明，不重複列）；兩者都沒有則不顯示。
  背景工作的遷移與合併狀態、快取統計的名稱一律顯示中文（`jobStateText`、`cacheName`）。
  「背景工作」表的升級資料整理共六項：問題排行資料整理、來源名稱鍵回填、處理狀態遷移、權限異動遷移、首見日合併、風險事件資料整理（風險事件來源鍵回填）。六項全部完成或略過、而且首見日合併失敗 0 次時併成一列「升級資料整理：完成」；否則只列還沒好的那幾項。風險事件那一項在其他五項完成後才開始跑、進度整批跑完才更新，未完成時只寫「尚未完成」。「記憶體」卡（`#health-memory`、`#health-memory-caches`）以兩欄表列出工作集（目前／峰值）、私有記憶體、.NET 堆、.NET 硬上限（附已用百分比與設定百分比；沒設 `HeapHardLimitPercent` 時改稱「.NET 可用記憶體」並標「未設硬上限」，數值為 GC 可用總量＝實體記憶體或容器上限）、GC 已提交、大型物件堆（LOH）、GC 模式（Server／Workstation，有值時附保守回收設定）、Gen2 回收次數、SQLite 堆（非 Sqlite 顯示「不適用」）與 NLog 規則數，數字一律以 MB 整數顯示、讀不到顯示「—」；下方另有快取統計表（快取、條目、元素、命中率，分母為 0 顯示「—」）。.NET 堆占 GC 可用總量（有設定時即硬上限）的比例達 85% 時整體狀態為 `degraded`，同時 `memoryWarning` 為真，卡片上方顯示黃色「警示」徽章與「.NET 記憶體已接近上限（硬上限），排程可能因記憶體不足中止」（未設硬上限時括號內為「本機可用記憶體」；runtime 未設 `HeapHardLimitPercent` 時讀回的值是 0，一律視為未設定）。
  「背景工作」表的「主機日恢復」列（`HealthDetailDto.HostDayRecovery`，`HostDayWorkflowRecoveryHostedService.GetWaitingSummary`）：沒有等待時「正常」；
  只有排隊等逐列恢復的超大主機日時「排隊處理中 N 筆」；有內容無法解析、主機編號無效或超過單列上限的列時「需要檢查 N 筆」並附原因分布（DB-SPEC 主機日工作流狀態）。「需要檢查」的筆數並入整體狀態（`hostDayRecovery`），排隊處理中不算。
  「背景工作」表的「詢問 AI（站台啟動後）」與「詢問 AI 的回覆時間」兩列（`HealthDetailDto.AiQuestions`，`AiQuestionQueue.GetStats`）：問了幾題、排過隊幾題、失敗幾題、因人多被拒幾次，以及成功的回覆在 15 秒內／15～30 秒／超過 30 秒各幾題（從送出算到完成，含備料與排隊）；重啟歸零，不影響整體狀態。
  「背景工作」表另有「最近一趟分析」、「保留清除」（最近一次有段失敗時列段名）與「PRTG 同步警告」（PRTG 未啟用不列）三列，對應整體狀態的 `lastRun`、`retention`、`prtgSensorsEmpty`／`prtgDevicesPurged`。
  「背景工作」表的「密碼欄位加密」列在金鑰來源後接金鑰檔位置提示（`HealthDetailDto.CryptoKeyLocationWarning`，由 `CryptoKeyBootstrapper.EvaluateKeyLocationWarning` 啟動時算一次）：來源 `env` 不提示；`embedded` 提示金鑰檔無法建立；`file` 且金鑰檔路徑（`GetFullPath`、補分隔符比到目錄邊界、Windows 不分大小寫）位於 `AppContext.BaseDirectory` 之下時，提示重新部署會清掉金鑰檔。此提示**不併入** `degraded`／整體狀態（預設安裝 DataRoot 留空即此情境）。
  新鮮度的成功判定走 `BatchRunExtensions.CountsForFreshness`：排程取數趟，或完整範圍（`BatchRun.Scope == full`）的手動取數趟，狀態為成功或有警告；AI 趟、範圍縮小的手動趟與 console 舊趟不算。全站告示（只給 Maintain／DevMonitor）在過期時多一句原因（`freshnessReason`）：`credentialIssue`（有憑證解不開；金鑰不符但全部解得開時不算）優先，Maintain 附 NetIQ 維護與 PRTG 維護連結，只有 DevMonitor 時附管理者聯絡人；其次是 `lastRunStatus`（最近一趟排程取數失敗、已停止、異常中斷）；其餘視為排程沒在跑，提示確認站台常駐。摘要信文字不變。過期狀態可按
  「確認並靜音」並指定「靜音到」日期，該動作寫入 `health_freshness_ack` 稽核。健康頁的
  正常徽章只表示目前檢查結果，不代表 NetIQ／PRTG 外部資料一定完整；外部資料需分別到
  「排程作業」與「PRTG 維護 > 環境探測」確認。`/api/health/freshness` 有 30 秒全站快取（內容與使用者無關，管理員聯絡名單在快取外依檢視者另填），確認靜音與排程設定儲存後立即失效。
- 集中批次 appsettings.json（AI 位址）與程式碼常數（未處理等級門檻、補充／留存天數）
  的可調整項目，單一表單對應同一份 `SystemSettingsDto`：
  1. **層級與顯示**：以按鈕反白選擇
     哪些嚴重度（High/Medium/Low）納入未處理計算，套用於問題查詢頁、風險日詳情頁與儀表板待辦
     （單點事實來源 `DayHandlingDerivation`／`RecordDetailQueryService.ToIssueDto`）。預設 High/Medium，
     與改版前寫死的 Low 規則行為一致；既有設定殘留的 `Critical` 於讀取時正規化為 `High`
     （`SystemSettingsService.NormalizeLegacySeverities`），既有部署不需手動改設定。同組勾選另驅動**層級顯示模式**（`SeverityDisplayMode`）二選一
     ：
     - `DefaultHidden`（預設）：詳情頁嚴重度篩選預設只亮勾選層級（初始值經 `RecordDetailDto.UnhandledSeverities`
       帶給前端，僅首次載入初始化、批次套用重載不重置），未勾選層級的篩選鈕仍在、可手動點開；
       儀表板、報表與問題查詢頁統計不受影響（仍計入全部層級）；**例外**：儀表板與報表的「風險類型」卡片
       （`RecordStatsBuilder.BuildCategoryCards`）不論模式，永遠只計勾選的層級。
     - `SiteHidden`：未勾選層級在**後端查詢層全站排除**——過濾收斂在 `RecordRepository` 單一咽喉點
       ，
       詳情頁、AI 對話指定問題清單、儀表板類別卡、報表統計、問題查詢分組視圖全部同一套過濾，沒有例外頁。
       **明確不動**：日風險等級的判定結果與報告 txt（批次已算定的證據層，不可事後改寫）。
  1b. **日風險等級顯示**：
      高／中／低三顆按鈕，「高」鎖定恆選（`SystemSettingsService.Update` 驗證，全隱藏會讓
      儀表板永遠空白）。未勾選等級的風險日**整筆**從查詢/統計消失——記錄層走
      `RecordRepository` 的單一咽喉（`TryApplyDayRiskVisibility`/`GetVisibleDayRiskLevels`）；
      依問題視角繞過咽喉直接下推聚合，改由 `RecordListQueryService.ResolveVisibleDayRiskLevels()`
      把同一組值傳給 `Aggregate`／`LatestOccurrences` 當母體（§10），兩條路徑同一份設定，
      套用於 `Query`/`QueryPage`（即儀表板 KPI／主機排行／群組概況、報表 KPI／趨勢／排行、
      問題查詢三視角）。兩個顯式豁免：`GetOne`（風險日詳情直連，本來就不走 filter 路徑）與
      `GetHostDetail` 時間軸（`applyDayRiskVisibility=false`——被藏的日子顯示成「無分析紀錄」
      灰格會說謊，時間軸必須看完整證據）。一般使用者（非 Maintain）經
      `GET api/settings/display`（無 `[Permission]`，比照 `HostsController` 先例）取得目前顯示範圍，
      用於儀表板 KPI 卡、報表趨勢圖 series、問題查詢篩選 chip 的顯示/隱藏。
  2. **AI 服務**（頁籤內有「測試連線」鈕 `#ai-test-btn`：`POST api/admin/setup/ai-probe`，與初始設定精靈同一個探測，測的是**已儲存**的設定，剛改的欄位要先儲存；AD、郵件本來就有測試鈕）：提供者三選一（`Local` 本機 OpenAI 相容端點／`OpenAi` 官方／`AzureOpenAi`，
     預設 Local ＝ 升級前的既有行為）＋位址＋金鑰（write-only，金鑰密文存 DB）＋模型名稱，
     Azure 另有部署名稱與 API 版本。請求組法依提供者而異：Local／OpenAi 走
     `{base}/v1/chat/completions` 帶 `Authorization: Bearer`；Azure 走
     `{base}/openai/deployments/{deployment}/chat/completions?api-version=…`、認證改
     `api-key` 標頭且主體不送 `model`（由 deployment 決定）。「算不算已設定」的必填欄位
     依提供者而異，`AiSettings.IsConfigured` 與 `WebAiService` 共用同一份判定
     （分開寫會漂移成「首頁說可用、實際建不出客戶端」）。**本頁是 AI
     全部參數的唯一事實來源**：`TimeoutSeconds`/`RetryCount`/
     `RetryDelaySeconds`/`JsonRetryCount`/`MaxTokens`/`DeepDiveMaxTokens`/兩個 penalty/
     `AiExtraRequestFieldsJson`（JSON 物件文字，存檔驗證格式）在本分頁的**進階參數折疊區**
     （`<details>`）。生效路徑：批次經 `RuntimeSettingsResolver.
     ApplyAiAdvanced`（每次執行重讀）；Web 互動情境把進階參數指紋納入 `SettingsBoundClient`
     快照，存檔即重建客戶端。位址留空＝刻意停用 AI（無任何退路悄悄接手）。
  2b. **分析參數**：伺服器角色描述（`ServerDescription`，帶入 prompt）、
     體檢間隔天數（`CheckupIntervalDays`）、額外監控權限異動的資料夾（`WatchedFolders`，
     一行一路徑）、掃描頻道（`AnalysisChannels`，一行一頻道全名、空＝預設六頻道；只正規化
     不驗證已知性——自訂頻道是既有設計，拼錯會在分析時誠實申報「不存在／不適用」）、
     CSV 匯入上限（`ImportMaxFileSizeKb`/`ImportMaxRows`，每次上傳即時讀取）、
     **權限異動欄位對應**（`PermissionOperatorFields`／`PermissionMemberFields`／
     `PermissionGroupFields`／`PermissionObjectFields`，四個語意角色各一個多行輸入、
     一行一個自訂欄位名；空＝只用內建的官方欄名）。事件來源用非標準欄位名時才需要設定，
     解析時與官方欄名同權重併入、同名時官方語意優先；設定值經
     `RuntimeSettingsResolver` → `AppSettings.Permissions.FieldMappings` 傳到解析器
     （設定必須有消費端，見「不要做」）。**既有資料不會因為改了對應而重新解析**——
     重剖回填是升級時的一次性工作。
  2c. **AI 進階參數的「還原預設值」**：`GET api/admin/settings`
     多回一個 `AiAdvancedDefaults` 子物件，值由 `new SystemSettings()` 取得——**出廠值的單一
     事實來源仍是 Core 模型的屬性初始器**，前端不硬編第二份。按鈕只把九個欄位填回表單、
     **不直接落盤**（仍走整頁單一 form 的「儲存」，未儲存提醒照常亮起）。
  2c-2. **AI token 用量統計**：AI 頁籤最下方一區，顯示今日消耗、
     累計消耗（含累計起算日）與累計呼叫次數，可展開近 30 天每日明細
     （日期／呼叫次數／prompt／completion／總計）。
     **計量母體＝實際發出的 HTTP 呼叫**：含因空回應或格式不合而重試的每一次；
     命中 `AiCacheStore` 的呼叫不經 `AIService`，不計入。計量點掛在 `AIService`
     這個唯一 HTTP 出口而不是各呼叫端（呼叫端有六處以上，且上層還有快取，在那裡記會把
     沒真的呼叫的也算進去）。部分地端模型不回 `usage`，那些呼叫次數照計、token 記 0，
     畫面另行提示有幾次未回報。
     另有兩個估費單價（`AiInputPricePerMillion`／`AiOutputPricePerMillion`，每百萬 token，
     0＝不估費），**跟著整頁 form 儲存、不另做儲存按鈕**；金額由前端即時試算
     （單價一改就要重算，後端算好送過來等於每改一個數字往返一次），純試算不影響呼叫行為，
     畫面不標幣別符號。「清空重新計算」歸零每日與累計、起算日重設為今天，**不可復原**，
     走既有的破壞性操作確認，並留稽核（含清空前的量——不留的話事後無從回答「當時累計到哪」）。
     統計存放走 `lf_blobs` 單例 blob（見 [DB-SPEC.md](DB-SPEC.md)），跟著 DB 備份與搬遷走。
  2d. **外觀／品牌**：主標題
     （`BrandName`，空＝回退 `LogForesight`）、副標題（`BrandSubtitle`，**出廠值
     「事件日誌預警」不含「Windows」**——Linux 規則面已就緒，寫死 Windows 名不符實；
     空＝不顯示副標題）、自訂圖示（`BrandIconDataUri`，**只收 PNG／JPG** 的 data URI、
     解碼後上限 64KB，**刻意不收 SVG**：SVG 可內嵌 script，不為單一裝飾功能開驗證面）。
     **消費端是伺服器端渲染**：`_Layout.cshtml` 與 `Login.cshtml` 經 `IBrandProvider`
     （Services，只暴露品牌三欄給 View，不讓 View 碰 Persistence）直接輸出——側欄品牌是
     每頁第一眼，等前端 fetch 回來才替換會閃動。
     **版面**：兩處共用 `Views/Shared/_Brand.cshtml`（`.lf-brand`，尺寸差異只由
     `--sidebar`／`--login` 變體的 CSS 變數表達）。副標題的對齊由 `core/brand-align.js`
     量測後決定——自然寬度小於主標題時撐開 `letter-spacing` 與主標題左右貼齊，
     大於等於時字距歸零靠左對齊（過長由 CSS 省略號截斷）。`text-align: justify`
     對單行不生效，而兩段文字都是設定值、字數不固定，故無法純 CSS 處理。
  3. **AD 驗證**：啟用開關＋伺服器清單（一行一台，依序
     嘗試）＋進階（SearchBase／SearchFilter）。開啟後不論 appsettings 的 `Auth:Provider` 為何，
     登入一律改用 DB 設定的 AD 伺服器驗證（`DynamicAuthenticationProvider`，存檔即生效不必重啟）；
     bind 用登入者自己的帳密，**不儲存任何服務帳號密碼**。serverAdmin 本地救援帳號不經 Provider，
     是 AD 設定填錯時的逃生門。另提供「測試連線」（`POST api/admin/settings/ad-test`）：
     用管理者當場輸入的帳密對表單目前的伺服器試 bind（未儲存也能測），密碼不落盤、不進稽核 detail。
     同分頁另有**使用者名稱顯示規則**（`AccountDisplayRules`，`#account-display-rules`）：
     一行一條 `樣式 => 取代文字` 的 .NET 正則規則（取代文字留空＝刪除、`#` 為註解、依序套用），
     用來把使用者名稱裡的公司名稱等前後綴拿掉。**只影響顯示**——資料庫存的仍是原始帳號，
     改規則後既有紀錄立即套用；但分析當下就寫進分析紀錄與報告內文的帳號文字不受影響
     （那是入庫值，要套新規則得重新分析）。存檔時逐行驗證樣式可否編譯，不合法回 400 並指出行號；
     前端只擋「缺 `=>`／樣式為空」這類與引擎無關的格式錯誤（JS 與 .NET 的正則語法集不同，
     在前端驗語法會誤擋後端接受的規則）。套用點分兩類：
     （a）事件資料裡的帳號字串——權限異動清單的操作者／目標帳號與摘要說明、風險日詳情的
     登入失敗明細帳號欄；（b）**系統使用者主檔的顯示名稱**——凡把 `lf_users.DisplayName`
     放進回應 DTO 的服務層一律經 `IUserDisplayNameService`（單點套用；側欄登入者、
     使用者管理、指派／處理人下拉、稽核、匯入、負責人清單等全站出口），`(帳號)` 尾綴
     不受規則影響。**指派下拉的置頂比對契約**：`HandlingDto.OwnerNames` 與
     `/api/admin/users` 的 displayName 是逐字比對鍵，兩端必須同時套規則
     （有契約測試釘住，只套一邊置頂會靜默失效）。
  4. **資料保留**：六個天數設定的**下限一律 90 天、上限 3650**（`SystemSettings.MinRetentionDays`，
     出廠預設與下限的單一事實來源都在 `SystemSettings` 的 `Default*` 常數，其他地方引用不另寫一份）。
     下限只在**寫入時**驗證（DTO `[Range]`＋設定頁）——**讀取端不 clamp**，既有部署存過的
     較短天數照舊生效，升級不會偷改任何人已儲存的設定。
     首次執行回補天數（預設 120，不刪資料，畫面上另立小節）、
     歷史資料保留天數（預設 180，需 ≥ 回補天數）、
     **原始事件內容保留天數**（`RawEventRetentionDays`，預設 120，不可大於歷史保留，
     前後端皆驗證）——同時控制每日紀錄的原始樣本訊息與風險 log 暫存
     （`lf_risky_events`，供「詢問 AI」對話優先取用，見 §9.3；回補超過此天數的日子
     直接跳過寫入，見 `RiskyEventSelector.WithinRetention`）；
     **執行歷程保留天數**（預設 120，批次執行紀錄/診斷與匯入紀錄）與
     **稽核與追責紀錄保留天數**（預設 730，同時控制操作稽核、權限異動紀錄與處理歷程）與
     **報告保留天數**（`ReportRetentionDays`，預設 180，管三種報告的全文）——
     批次每晚啟動時依這些天數清理。設定面板每項均為「標題／常駐說明／天數輸入框」直列式。

     報告保留天數**不可大於歷史資料保留天數**（前後端皆驗證）：報告全文存在資料庫，
     超過歷史資料保留天數之後對應的分析紀錄已被清除，那些報告在站上不再有任何入口可以點開，
     留著只是佔資料庫空間。該欄位的常駐說明必須明說**報告全文存在資料庫、會佔用資料庫空間**，
     並顯示實測用量（目前已存份數與概略 MB，來自 `lf_reports`）——只寫天數會讓管理者在
     不知道代價的情況下調長保留期。
  5. **郵件通知**：啟用開關＋
     SMTP 連線四欄（伺服器／Port／TLS／帳號，密碼 write-only 比照 AI 金鑰的三態處理——
     `SmtpHasPassword` 唯讀顯示是否已設定、`SmtpPassword`／`ClearSmtpPassword` 寫入）＋
     寄件人／收件人（一行一位 textarea，與 AD 伺服器／監控資料夾等既有 `List<string>` 欄位
     UX 慣例一致）＋「同時通知負責人（問題負責人優先，其次主機負責人）」開關
     （`MailNotifyHostOwners`，逐主機日路由：該日問題命中問題負責人規則
     即通知問題負責人、取代主機負責人）＋摘要納入門檻（`MailMinRiskLevel`）＋三路
     觸發開關（執行結束後摘要／每日定時＋時刻／每週定時＋星期＋時刻／高風險即時）＋
     「期間內無達門檻風險日時不寄摘要信」開關（`MailDigestSkipEmpty`，預設 false 照寄——
     無事的信同時是系統存活訊號）＋標題模板
     （可用變數 `{site}`/`{host}`/`{date}`/`{risk}`/`{type}`/`{summary}`）＋信件開頭文字＋
     已暫停寄送的收件人清單（見下方）＋「交辦單通知（建立／改派／取消與夜間摘要）」開關
     （`MailNotifyWorkOrders`，預設關；內容見 §9.4b「通知」）＋「交辦摘要時刻」（`MailWorkOrderDigestTimes`，預設 08:00、12:00，1～4 組、不可重複；每日、每週、交辦三種時刻共用 `InputParsing.TryParseClockTime`，接受 `H:mm`／`HH:mm`、分鐘必須兩位，儲存時以 `NormalizeClockTime` 正規化為 `HH:mm`，`09:30:00`、`24:00`、`9:3` 不合法）＋「站台網址」（`SiteBaseUrl`，選填；消費端 `MailLinks`，信件連結前綴）＋「管理者提醒間隔（天）」（`EscalationReminderDays`，預設 3、0～30，0＝不寄提醒信；消費端 `AdminReminderService`，內容見 §9.4b「通知」）。
     **自動派工在獨立的「派工」頁籤**（`data-tab="dispatch"`，網址 `/admin/settings#dispatch`；設定鍵 `AutoDispatchEnabled` 與儲存流程不變，仍在同一個設定表單一起儲存）：
     「夜間分析後自動派工」開關（預設關）、三條常駐說明
     （候選人：派工池群組成員，排除暫停接單、看不到該主機的人；負載：進行中交辦單的進行中成員數，挑最輕的人；
     不派工的情況：問題靜音中、命中抑制或已知雜訊、嚴重度未達門檻、該主機已標示不再打擾）、
     沒有任何派工池群組時的警告（儲存照樣允許，夜間記一則警告），以及與規則頁共用的工具決策表。
     頁籤底部連到系統健康頁的「派工就緒」卡；待派頁與就緒卡都連到這裡。
     「測試寄信」（`POST api/admin/settings/mail-test`）用表單目前值試寄一封，不需先儲存，
     密碼欄留空時 fallback 已儲存的密文；回報成功或含 SMTP 錯誤細節（管理者對自己測試，
     細節可顯示，比照 AD 測試連線的語意）。三路觸發與寄送實作見 §10.2 的
     `MailNotifyStateStore` 對照列與 docs/RULES-SPEC.md／docs/DETECTION-SPEC.md 相關段落。

     **通知窗口固定查近 14 天**：分析永遠只
     產出到昨天（`MissingDateFinder` offset 從 1 起算、`AnalysisOrchestrator` 固定分析
     `yesterday`），所以 `NotifyAfterRunAsync()` 不接受日期參數（以「今天」為窗口會導致執行摘要與
     高風險即時通知兩路永遠零筆不寄、每日摘要天天寄一封「無事」假信），內部固定查近 14 天（`NotifyLookbackDays`，
     對齊立即執行回補天數上限）不含今天的窗口，靠 `UrgentSentKeys`／`SummarySentKeys`
     去重（`SummarySentKeys` 的語意是「尚未摘要過的達門檻主機日」）。
     每日／週報窗口的 `To = 昨天`，語意對齊「今天以前發生了什麼」。

     **去重鍵只看信件內容**：鍵裡的內容指紋（`HostDayWorkflowFingerprint.ForMailContent`）不含「AI 已分析」「AI 待補」「詳情已清除」三個狀態旗標——AI 寫回只翻轉這些旗標，信件內容沒變，不重寄也不留下待送項目；風險等級、問題清單、告警仍納入，AI 上調風險等級視為內容變更、重新通知。升級前存下的鍵由 `LegacyKeySent` 以三旗標八種組合辨認；工作流帳本裡升級前的郵件意圖，由收尾規劃以同一套辨認（`LegacyMailPartMap`）把已收部分接到新意圖，郵件腿不會因升級而退回未完成（兩者升級滿 14 天回望期後可移除）。

     **待送項目的出口**：即時通知 `UrgentOutbox` 的終態為 `smtp-accepted`、`cancelled-formal-revoked`、`no-qualified-recipient`、`superseded`（判定單一出口 `MailNotifyStateStore.IsTerminalUrgentStatus`）。每趟正常算出本趟候選後，非終態且鍵不在候選裡的項目（紀錄編號改變、滑出回望期、紀錄已刪除）標為 `superseded`（已被取代，不改更新時間）；該主機日這趟取不到工作流版本（父紀錄未完成、恢復等待中）時不判斷；讀取紀錄失敗、例外或取消的那一趟不清理。同一把鍵之後又被算出時照常回到 `pending`。`superseded` 項目不論收件人狀態都算完全終態，超過保留期隨 `PruneTerminalUrgentIntents` 移除；維護頁的通知處理狀態對它不列收件人狀態。

     **重試退避**：`RetryPendingUrgentAsync`（排程每 60 秒呼叫）只在有「非終態且尚未記為已寄」的項目（另含狀態為「無合格收件人」但仍有收件人送達結果不明、且紀錄還在 14 天回望期內的項目——回望期內整套重跑會把該紀錄當未寄候選補寄，回望期外沒有路徑處理它，不再觸發），且郵件與即時通知都啟用時才重跑整套通知（停用期間待送項目保留，重新啟用後下一分鐘補寄）；重跑後沒有進度（沒有項目變成終態、也沒有收件人新變成 `smtp-accepted`）就把下次允許時間往後排，間隔 1→2→4→8→16→30 分鐘封頂；有進度、系統設定 `Revision` 改變、或取數結束觸發的 `NotifyAfterRunAsync` 成功跑完時回到 1 分鐘。取數結束觸發的通知本身不受退避影響。退避狀態只放記憶體（時間用注入的 `TimeProvider`）。

     **收件人可見範圍過濾**：三路信件都改成雙層內容——
     全站統計行（數字，不含主機名，所有收件人都看得到）＋收件人自己可見範圍內的內容（僅解析
     得到帳號、且該帳號可見範圍涵蓋的主機；`IVisibilityService.GetVisibleHostIdsFor` 同一套
     規則，經新增的 `HostVisibilityResolver` 靜態類別讓 Singleton 的 `MailNotificationService`
     與 Scoped 的 `VisibilityService` 共用同一份邏輯，避免各自維護一份而漂移）。收件人 email
     對應不到任何啟用中帳號（自由文字地址，如共用信箱）時只收統計行，不含任何明細——權限
     無從判定時預設最小揭露。

     **週報的全站未結案**：週報固定附一句全站（不分收件人）還沒結案的主機日數，0 筆時寫「共 0 筆」；
     統計失敗時這一段改寫「這次沒有算出全站還沒結案的數量，請到站台的問題查詢查看。」，其餘照寄並記 Warn。
     算法與報表「還沒結案」同一份（`DayTodoCalculator`，Singleton、不依賴登入者；含沒人處理過的日子、
     不含靜音中的問題、合併主機併回存活主機），主機清單是全部啟用中的主機，期間是站台時鐘的今天往前
     `RetentionDays` 天到今天，風險等級是「高、中」與日風險等級顯示設定的交集。句子寫出實際算進去的
     等級與起訖日期；下一行的連結帶同一組條件（`records?view=detail&statuses=open,in_progress&riskLevels=…&from=…&to=…`，
     經 `MailLinks.Build`；沒設定站台網址就不附）。連結打開的清單帶處理狀態條件，符合的主機日超過 50,000 筆時
     會要求縮小範圍（`RecordListQueryService.HandlingFilterCandidateLimit`），信上的數字不受影響。

     **單位**：執行摘要與週報的統計行數的是主機日（「N 個主機日」）；高風險即時通知主旨的 `{host}`
     數不重複的主機，只有一台時寫主機名。交辦信單上的數字是主機數（「N 台」），新增、復發、代為結案數的是成員（「N 件」）。

     **內容為問題優先**：執行摘要／每日週報的第二層是**問題優先區塊**（`MailIssueDigest.Build`，依 (Source,
     EventId) 分區——逾期＞新出現＞擴散中＞其他高風險，一個問題只落一區；只有「其他高風險」
     依嚴重度過濾，其餘三區的訊號本身已是優先理由），逐主機日明細為一行「請至站台」連結；
     高風險即時為「問題優先區塊＋主機日附錄」雙節並存。行數上限沿用既有常數（`SummaryBodyLineLimit=50`／`UrgentBodyLineLimit=20`），
     摘要／週報的行數語意是「問題行數」；**即時信是兩節各自套用同一個 20 行
     上限、各自截斷**（問題優先節計問題行、主機日附錄節仍計主機日行，單封信最多 40 行明細）。`MailIssueDigest` 與 `OccurrenceStatusResolver`
     皆為 Singleton（`OccurrenceStatusResolver` 自身相依
     全是 Singleton，沒有 captive dependency 疑慮），批次內相同可見範圍的收件人共用同一次
     查詢結果（`BuildIssueRowsCached`，以 hostIds 集合排序後的字串為鍵）。
     **母體與站台顯示政策一致**：問題優先區塊同樣套用「可見嚴重度」與「日風險等級顯示範圍」
     （每次 `Build` 讀一次設定後傳給三個聚合查詢）——被站台隱藏、網站任何頁面都看不到的問題，
     不該只在信裡冒出來。因 `MailIssueDigest` 是 Singleton，設定值取自 Singleton 的
     `ISystemSettingsStore` 並經 `SystemSettingsService` 的 static 解析方法轉換，
     **不可注入 Scoped 的 `ISystemSettingsService`**（captive dependency）。
     與儀表板的差別只有一處：儀表板對「顯示範圍交集為空」有 `nothingVisible` 短路，
     郵件沒有——設定頁的寫入端不允許把日風險等級全部取消勾選，只有手改 DB 才到得了那個狀態，
     且 `IIssueAggregateQuery` 現行實作對空集合一律回零筆（不是「不限制」）。

     **收件人跨輪失敗排除**：單一收件人連續寄送失敗達 3 次
     即從後續寄送清單排除（`RecipientFailureStreaks`），不再讓一個打錯的地址拖累全域收件人
     每輪重複收信；寄送成功即歸零，設定頁儲存郵件設定時整份清空（改正地址後從零重新累計）。
     熔斷（本輪 SMTP 整體異常、連續失敗 3 次即停止本輪剩餘寄送）跳過的
     收件人不計入這個跨輪計數——熔斷是「本輪沒嘗試」，不是這個收件人本身的問題。已暫停的
     收件人同時顯示在設定頁與 `/api/health/detail`（`SuspendedMailRecipients`）。
     `/api/health/detail` 的 `MailContributionLedger` 帶出郵件貢獻帳本狀態：`OccupiedKeys`（已寄＋舊格式保留＋寄送中預約，去重）、`Limit`（12,000）、
     `LastFullAtUtc`／`LastFullRecipient`（最近一次真的滿載略過的收件人，僅行程內記憶，重啟後清空）；
     系統健康的背景工作表在佔用數達上限 90% 或有滿載紀錄時才多一列「郵件貢獻帳本」，否則不顯示。
     `/api/health/detail` 另有首見日合併狀態：`IssueFirstSeenSeedState`
     （not_started／running／completed／skipped／failed）、`IssueFirstSeenSeedFailures`、
     `IssueFirstSeenSeedError`；連續失敗達 3 次即視為 degraded（見 DB-SPEC 首見日段）。

     **記憶體（`Memory`、`MemoryWarning`）**：`/api/health/detail` 的 `Memory` 為 `MemorySnapshotDto`，欄位 `CapturedAt`、`WorkingSetBytes`、`PeakWorkingSetBytes`、`PrivateBytes`、`PeakPagedBytes`、`ManagedHeapBytes`、`GcHeapSizeBytes`、`GcCommittedBytes`、`GcFragmentedBytes`、`LohSizeBytes`、`HardLimitBytes`、`Gen2Collections`、`IsServerGc`、`GcConserveMemory`、`GcHeapHardLimitPercent`、`SqliteHeapBytes`、`SqliteHeapHighwaterBytes`、`NlogRuleCount`、`HardLimitUsagePercent` 與 `Caches[]`（快取名稱、條目、元素、命中、未命中、淘汰、超大拒收）。`NlogRuleCount` 在常駐 target 下恆為常數，用途是偵測執行期誤增規則（數字變動就代表有程式動態掛載了 NLog 規則）。
     數值單位為 bytes，除 `CapturedAt`、`Gen2Collections`、`IsServerGc` 與 `Caches` 外皆可為 null：第一次 GC 前讀不到的項目、非 Sqlite 的 SQLite 堆、provider 尚未初始化時為 null。儲存探測失敗時仍會填（記憶體讀取不碰資料庫）。`MemoryWarning` 為託管堆占上限比例達 85% 時為真，並使整體狀態為 `degraded`。

     **資料層慢查詢（`TopSlowOperations`）**：除了總操作數／慢操作數／門檻（2000ms）與單一最慢值，
     `/api/health/detail` 另外帶出**最慢的前 10 支**操作，每支含操作名稱（`分類:方法名`，
     例如 `prtg:GetValues`、`log:audit:ReadPage`、`permchange:Query`）、達到門檻的次數、
     最大耗時與最近一次發生時間，依最大耗時由大到小；只有單一最慢值時，
     管理者知道「最慢 7 秒」卻不知道是哪幾支慢、各慢幾次，無從決定要去看哪一頁。
     埋點涵蓋紀錄查詢、問題彙總、處理狀態、blob、PRTG 鏡像、行式日誌（稽核／執行紀錄）
     與權限異動這幾個 store 的對外查詢方法。系統健康頁的「慢查詢」卡顯示這份清單，
     **清單為空時顯示「尚無慢查詢」**而不是一張空表。

     **信件內容廣泛化**：明細行移除 `Headline`／`RiskBasis`
     （判定依據），只留主機、日期、風險等級、錯誤／警告數量——不揭露具體錯誤內容。

     **N+1 修正**：一次通知批次改用主機／使用者字典
     （`MailContext`），不再逐筆紀錄各自呼叫 `Store.Get()`（每次呼叫整份 blob 反序列化）。

     **統計行的涵蓋範圍**：高風險即時通知的統計行用**未經收件人過濾**的 pending 總數
     （與 `SendRunSummaryAsync` 同一做法）——若改用收件人自己可見範圍現算，部分可見的收件人
     看不到的主機日連數字都不會被提到，卻會因寄送成功而被 `MarkSent` 的 zero-coverage
     fallback 標記為已通知，形成「沒人被告知過」的靜默漏寄。
     `ResolvePerRecipient` 的 `GetVisibleHostIds` 在迴圈內對每位收件人只算一次，
     不放進 `Where` 的 predicate（LINQ 對每個來源元素各求值一次＝每筆 record 重跑一次
     store 全表掃描的 N+1）。

     **其餘通知邏輯改進**：
     (A) **RiskLevels 下推查詢層**：三路通知的達門檻過濾不先全量撈近 14 天再記憶體過濾，
     2000 台×14 天在門檻「高」時撈回的絕大多數是用不到的中低風險列——`RecordQueryFilter`
     增列 `RiskLevels`，`RiskLevels.AtOrAbove(min)`（未知門檻 fail-open 回全部）算出集合後
     下推到 `EfAnalysisRecordStore.ApplyPushableFilters`，記憶體端保留同一道過濾當雙保險。
     (B) **通知閘門改「成功或有產出」**（`RunOutcome.ShouldNotify = Success || AnyRecordsWritten`，
     `ComputeAnyRecordsWritten` 從 orchestrator 結果推導）：本機與 NetIQ 並行後，本機環境性
     失敗會讓整趟 Success=false，但 NetIQ 可能已完成數百上千台的分析——原閘門會把已完成的
     高風險通知一起靜音（症狀是延遲一天補寄，難察覺）。
     (C) **啟用時預填已通知**（`MarkExistingRecordsAsNotified`，內部 try/catch 不弄掛設定儲存）：
     郵件由關轉開時把窗口內既有紀錄的 key 預填進 `SummarySentKeys`／`UrgentSentKeys`
     （逐路由獨立判定關轉開）——語意定案「從啟用起算」，啟用前的積壓不補寄、第一封信不轟炸。
     (G) **問題上報通知**（`NotifyEscalationAsync`，事件驅動第四路）：問題被回覆「無法處理」
     （escalated）時即時通知 admin 群組全部成員（`AdminMembersResolver`，Role==Admin 判定、
     群組改名不受影響；仍受 MailEnabled 閘門管控）。只在**轉入** escalated 時通知（單筆比對
     前狀態、批次／跨主機取「新轉入」子集，信件的問題數／主機數也只算該子集）——已上報過的
     問題改備註重存不重寄。fire-and-forget，內部 try/catch 到底，寄送成敗不影響狀態變更。

  **PRTG 不在本頁**：總開關、連線設定與全部擷取參數都在 `/admin/prtg`（§9.9e），
  歷史回填在排程作業頁（§9.10）。「資料保留」頁籤底部有一行指路。
  設定頁不送出任何 PRTG 欄位，故 `UpdateSystemSettingsRequest` 中的 PRTG 欄位
  **一律可空、有送才更新**（見 docs/PRTG-SPEC.md §7 的警語）。
- API：`GET/PUT api/admin/settings`（`Maintain`）、`POST api/admin/settings/ad-test`、
  `POST api/admin/settings/mail-test`、
  `GET api/admin/settings/ai-usage`（token 用量統計）、
  `POST api/admin/settings/ai-usage/reset`（清空重新計算，不可復原、留稽核）、
  `GET api/settings/display`（任何已登入者，公開子集，見上方 1b）
  （PRTG 相關端點見 §9.9e）

### 9.9c `/help/manual` 操作說明書與「問操作」（所有已登入者）

- **選單位置**：側欄「系統」分組最下方。操作說明書本身對所有已登入者顯示；章節依
  manifest 的 `requires` 過濾，維護章節與初始設定精靈連結需 `Maintain`。「問操作」同樣對所有
  已登入者開放，選段只從提問者看得到的章節挑。
- **首次載入不捲動**：進頁（含帶 `#章節` hash）只選章不捲動，免得頁首被跳過；只有換章（點選、`hashchange`）才平滑捲到內文。
- **內容存放**：`LogForesight.Web/HelpContent/`——`manifest.json`（`id`／`title`／`icon`／
  `keywords[]`／`related[]`／`type`／`href`；`icon` 對應 `icons.svg` 的 symbol id，各章節各配一個、盡量對齊真實側欄同功能頁面的圖示選擇；
  `type`／`href` 欄位：`type` 省略時預設 `"markdown"`（既有章節零改動），
  `type="link"` 的章節（目前只有第一項「初始設定精靈」，`href="/setup"`）沒有 Markdown 檔，
  前端渲染成導引卡）＋ 24 個章節 Markdown 檔（清單共 25 項＝24 md＋1 link），全部以
  **內嵌資源**編進組件（csproj 的
  `<EmbeddedResource>`，部署零額外檔案）。`HelpContentService`（Singleton，`Lazy<T>` 延後載入）
  以資源名稱尾碼比對（`HelpContent.{檔名}`）取出內容，不寫死組件的根命名空間前綴。
  - **雙版本內容（使用者簡明版 vs AI 詳細版）**：manifest 每章除 `file` 外可選帶 `aiFile`。
  - `file`：**畫面上顯示的使用者版**，要好讀，且受渲染器限制——
    `markdown-lite` 只支援粗體／行內代碼／清單（含一層子清單）／指令區塊／`#` 開頭行／GFM 表格，
    **標題層級不支援**；使用者版維持單層清單（寫法見 HELP-WRITING-GUIDE §5）。
  - `aiFile`：**只餵給 AI 問答當知識庫**，不會出現在畫面上，也因此不經渲染器——
    可自由使用巢狀清單、多層標題與表格，內容可以寫得比使用者版詳細得多
    （欄位定義、門檻數字、狀態流轉、權限差異、常見誤解）。
    寫法限制（例如不寫 LaTeX）見 [HELP-WRITING-GUIDE.md](HELP-WRITING-GUIDE.md) §5。
  - 兩者的單一匯合點在 `HelpChapter.ContentForAi`（`HelpContentService`）：
    有 `aiFile` 就用詳細版，沒有則 fallback 回使用者版。
    `GetManual()` 只塞 `Content`，**AI 版不會外洩到前端**；
    「問操作」選小節（`HelpSectionSelector`）與組提示（`ManualQuestionBriefer`）用的都是 `ContentForAi`。
  - 目前 24 章全數具備 `aiFile`；其中包含「PRTG 維護」、「資源守門」、「系統健康」、
    「我的交辦：三分鐘上手」與「權限異動檢核」（後者不設 `requires`，讓具確認權限的一般使用者也讀得到）。
    使用者版的寫法依 docs/HELP-WRITING-GUIDE.md。
  - **文件排版**：章節以 `renderAiText(..., { asDocument: true })` 渲染（只有說明書頁開啟，AI 回覆等其他呼叫端維持預設）：
    內文開頭的 `# 章名` 先拿掉（卡片 h2 已是章名）；`#`／`##` 行輸出語意 `h3.lf-doc__heading`、段落用 `p`、清單不帶 Bootstrap 間距 class；
    以「注意：」開頭的段落加 `.lf-doc__note` 提示框。樣式在 `pages.css` `.lf-doc`（行高 1.7、每行約 46em、段落與清單間距、只用既有 token）。
    章節圖示必須存在於 `icons.svg`（`HelpManualLayoutTests` 守門）。章節內的導覽、頁籤與按鈕名稱必須以目前頁面實際文案為準。
    說明書守門的基準是 `wwwroot/js/core/layout.js` 的導覽 `label`、對應 View 的
    `ViewData["Title"]`／可見標題與實際按鈕文字；測試應把 manifest `title` 當待比對值，
    不得只在 manifest 與 manifest 互相比對而放過舊名稱。`issue-owners` 的 manifest 標題是
    「問題負責與靜音」，須與 I5 導覽與頁面標題一致。
  - 網址 hash＝章節 id 時直接開該章（`/help/manual#alert-tools` 是規則頁與設定頁決策表的「完整說明」出口）。
    `#章節/小節` 指到小節（`##` 標題文字）：捲到該標題並把焦點移過去（含首次載入），網址保留小節；
    章節與小節各自 `decodeURIComponent`，小節找不到停在章首，章節找不到開第一章。
    前端帶小節的連結要有對應標題（`RunsProgressGuardTests`）。
- 精靈入口的 Hidden 過濾在 `HelpController` 層做（`GetManual(hideSetupWizard)`，讀
  `SetupWizardStateStore.Hidden`）——章節快取本身維持與狀態無關。
- **頁面版面**：左側章節目錄（`list-group`，每項含圖示）＋右側內容（單一 `GET /api/help/manual`
  一次取回 manifest＋全部章節內容，總量 &lt;200KB，不值得分節載入）；章節切換用 URL hash
  深連結（`#{章節id}`），章節結尾的「相關功能」連結（頁內導航項 `lf-nav-item`）沿用 manifest 的 `related`，人與 AI
  問答共用同一份關聯資訊。**章節內容區自然展開**：
  不用 `help-manual.js` 量測目錄卡高度、不把內容區塞進同高的 `max-height` 內捲動——否則內容
  一長就要在小視窗裡捲兩層（頁面本身＋內容區）。左側目錄卡 `position: sticky`
  跟著頁面捲動（`.lf-topbar` 非 fixed，不會擋住），內容區不設 `max-height`，多長顯示多長；
  md 斷點以下兩欄堆疊時 sticky 停用，交還瀏覽器自然高度。**目錄卡自身限高**：另須處理「目錄卡本身比矮視窗還高」
  這個情境——sticky 卡住後卡片仍渲染完整 14 列原生高度，超出視窗底緣的最後幾個章節在整段
  捲動範圍內都摸不到也點不到。比照 `.lf-sidebar` 的既有模式（見其註解）：
  `#help-chapter-nav-card` 加 `max-height: calc(100vh - var(--lf-space-4) * 2)`，卡頭固定、
  卡身（`.lf-card__body`）`overflow-y: auto` 內部捲動，矮視窗下超出的章節改用捲動觸及，不再
  永遠碰不到。
- **Markdown 渲染刻意不引入新的第三方庫**：沿用既有 `markdown-lite.js` 的安全子集（粗體、
  行內代碼、清單、指令區塊、標題轉粗體行、段落、**GFM 風格表格**（連續 `|` 開頭行＋下一行為 `|---|---|` 分隔列才判定為表格開頭，避免誤判含 `|` 的散文；
  段落續行迴圈也要中斷於表格開頭，否則散文起頭接的表格會被吞進同一段落當純文字；
  表格**續行**（body-row 消耗迴圈）需對稱套用同一道防呆，否則兩個真實情境會被誤吞
  ——(1) 表格後緊接（無空白行分隔）
  含行內代碼管線符號的散文（如 `` `netstat -an | grep ESTABLISH` ``）被拆進表格當資料列、
  行內代碼從中間被切斷；(2) 兩個 GFM 表格中間沒有空白行時，第二個表格的表頭被吞成第一個
  表格的普通資料列、分隔列原樣顯示成 `---`。做法：`hasPipeOutsideCode()`（先去除行內
  代碼再判斷是否還含 `|`，避免指令範例裡的管線符號被誤判為儲存格分隔）取代三處的
  `.includes('|')`；body-row 續行迴圈加上「下一行是不是另一個表格開頭」的中斷條件。
  這個中斷條件用**嚴格版**分隔列判定（每格至少兩條橫線，`isStrictTableSeparatorLine`）：
  GFM 的分隔格容許單一橫線，`| - | - |` 這種常見的佔位資料列會被寬鬆版
  誤判成新表格的分隔列、把一個表格拆成兩半；表格「開頭」判定維持寬鬆版不變（單橫線
  分隔列開新表格仍是合法 GFM，兩處語意不同）），全程
  `document.createElement`／`createTextNode` 組 DOM，不使用 `innerHTML`）——全站至今未引入
  任何可解析 HTML／連結的 Markdown 轉換庫（見該檔頭註解），即使手冊內容是自家資源、內容
  可信，仍照這個既有的 XSS 紀律走，不為單一頁面開一個新的渲染路徑。這是全站 AI 文字的
  單一渲染入口，表格支援對聊天面板／風險日詳情／儀表板／問題查詢等所有 AI 輸出面同時生效，
  不只限於本頁。
- **清單與指令區塊**（同一支 `markdown-lite.js`）：一行一行往下看，先符合的先算。

  | 順序 | 這一行是 | 怎麼處理 |
  |---|---|---|
  | 1 | 三個反引號開頭（有沒有縮排都算） | 指令區塊，到下一組反引號為止；裡面不看清單、標題、表格。沒有結尾時到文字結束都算在區塊裡。同一行後面還有反引號的（整個指令寫在一行）不是區塊，照一般文字行、顯示成行內代碼 |
  | 2 | 縮排兩格以上（且比清單第一項深）的「-」或編號，上面有清單項目 | 放進那一項成為子清單；只做一層，更深的放同一層 |
  | 3 | 其他的編號 | 接續或開始一份編號清單 |
  | 4 | 其他的「-」 | 接續或開始一份項目清單，不併進上一個編號步驟 |
  | 5 | 縮排兩格以上的一般文字，上面有清單項目 | 續行併進那一項；比子項縮得深才併進子項。縮排的表格與標題不算續行 |
  | 6 | 其餘 | 段落、標題、表格 |

  - 縮排的指令區塊放進所屬的清單項目，並去掉和開頭那一行一樣多的縮排；比子項縮得深才放進子項。放在上一層的指令區塊或續行之後，再出現的子項另起一份子清單，畫面順序與原文相同。
  - 項目內文直接是三個反引號（`1. ```powershell`）時，它是這一項指令區塊的開頭（伺服器端 `AiOutputSanitizer` 同一判斷）。
  - 編號清單以第一項的數字為起點；被其他內容隔開時，後面那一份靠自己的數字接續。
  - 隔一個空行後還是編號，或是縮排的子項、指令區塊、續行，視為同一份。
  - 已數到 2 以上又寫「1.」是新的一份；每一項都寫「1.」仍是同一份。
  - 同一步驟底下的編號子清單被指令或說明隔開時，後面那一份的原文編號沒有比前面大，就接著前一份的項數數下去。
  - 指令區塊沒有「複製」鈕。
- **AI 回答裡的 LaTeX 換成一般文字**（同一支 `markdown-lite.js`，經它呈現的文字都生效）：問這頁、問交辦單與問風險日的提示詞要求不用（`AiPromptParts.PlainFormatRule`），模型仍會寫，每日判讀則沒有要求，所以由程式處理：伺服器端在清洗出口轉（§8.6b），顯示端再轉一次（已存下的舊資料靠它）；不引入數學式套件。
  - 只放得下純文字的地方（清單的 AI 標題、滑過提示、匯出的 CSV）用 `aiPlainText()`，規則是同一份、粗體與行內代碼只留文字。AI 標題不直接指派 `textContent`（`AiStateUiTests` 守門）。
  - 只轉同一行、成對的 `$…$` 或 `$$…$$`，裡面要有反斜線指令，而且每個指令都認得；有一個不認得就整段原樣。例：`$01:02\text{:}09$` → `01:02:09`、`$\ge 90\%$` → `≥ 90%`。
  - 認得的符號：`\rightarrow`、`\to`（→）、`\leftarrow`、`\gets`（←）、`\Rightarrow`（⇒）、`\Leftarrow`（⇐）、`\leftrightarrow`（↔）、`\uparrow`（↑）、`\downarrow`（↓）、
    `\leq`、`\le`（≤）、`\geq`、`\ge`（≥）、`\neq`、`\ne`（≠）、`\approx`（≈）、`\times`（×）、`\pm`（±）、`\cdot`（·）。
    `\text{…}` 與 `\mathrm{…}` 留下括號裡的字；`\%`、`\_` 去掉反斜線；`\,` 與反斜線加空白換成一個空白。
  - 錢號裡只有一個符號時（`$\to$`、`$ \to $`）直接換。其餘寫法另看前後文：開頭的錢號前面不能是英數字或反斜線，結尾的錢號後面不能是英數字或底線，
    錢號內側不貼空白，`\text{…}` 與 `\mathrm{…}` 以外不能有中文等非 ASCII 字元。錢號在這個系統常有別的意思（電腦帳號 `SRV01$`、管理共用 `C$`、PowerShell 變數、金額），轉錯比不轉更糟。
  - 行內代碼與指令區塊不轉；分數、上下標等其他寫法原樣顯示；兩段公式緊貼在一起時，第二段可能保留原樣。
  - 不用「往回看」的正規式：Safari 16.4 之前的版本不認得，整支模組會載不起來。
- **問操作**（`mode=manual`，`ManualQuestionBriefer`；入口是全站的浮動對話，見 §9.12，說明書頁沒有另外的問答區塊）：任何登入者可用，不標實驗性。能問到什麼由章節決定——先依提問者的能力過濾章節
  （`HelpContentService.GetVisibleChapters`），看不到的章節不進選段，也就不進提示。
  1. **選小節**（`HelpSectionSelector`，純靜態）：AI 版內容依 `##`／`###` 標題切成小節，以 BM25 排序，標題、章名與 manifest `keywords` 各有加權；目前頁面對應的章節（manifest `pages`）優先，「這頁怎麼用」這種沒有關鍵字的問題也拿得到該頁的說明。
     上一題以較低的權重一起比對，「那第二步呢」才接得上。依序裝到 5,000 token 為止，裝不下的小節跳過、繼續試下一個。契約是 `HelpSectionSelectionTests` 的 20 句問句與 `AiPromptsTests`（各頁預設提問都要選得到內容）；改 AI 版標題前先跑這兩類。
  2. **提示**：固定要求台灣繁中、只依提供的內容作答、步驟最多五個、全文約 200 字、用畫面上的名稱、不叫使用者呼叫 API 或改檔案；沒涵蓋就回答「說明書未涵蓋這個問題」。附上一輪問答（每則最多 500 字）。使用者的問題放在資料界線內。
  3. **警示原因**：從系統健康（`health`）與排程作業（`runs`）兩頁發問，且本人有 `Maintain` 或 `DevMonitor` 時，附上目前的警示原因（`HealthAttention` 同一份判定）；頁面代號是前端送的，不能當成授權。
  4. **參考章節**：回答的 `chapters`（章節 Id 與名稱）是選進提示的小節所屬章節，不是模型自述引用了哪些；畫面列在「參考章節」，點了開該章。
- **明確不做**：向量 RAG／embedding、說明書全文塞進提示、問答寫入資料庫。
- API：`GET api/help/manual`（任何已登入者；回應依能力過濾章節）。發問走 `POST api/ai/questions`（§9.10）。

### 9.9d `/setup` 初始設定精靈（`Maintain`）

- **畫面層級（設計系統 v3）**：步驟標題 `lf-text-title`、detail `lf-text-meta`；「前往設定」是 `linkButton`（換頁）、「跳過此步」是 `button()`；AD／郵件／AI 三張內嵌表單的測試與儲存結果一律 `statusNote`
  （缺欄位與失敗為 `error`、`role="alert"`；測試成功為 `success`），欄位標籤是一般 `form-label`，不再疊 `small fw-semibold`。

- **一次攤開一步**：AD／郵件／AI 表單只有第一個未完成（未跳過）的步驟自動攤開，其他步驟給「展開設定」；使用者展開過或填過內容的表單不自動收起，
  重畫與背景更新沿用填過的表單（輸入與游標保留）；網址指定步驟（`/setup#ad`）時該步展開。
- **回答「設好了嗎」，與 `/api/health/detail` 的「現在健康嗎」刻意分開**（後者是六大塊維運
  訊號，硬併會讓它更難用）。`SetupReadinessService` 彙整十一個一次性設定步驟成 checklist：
  storage／ad／admin-account／dept-groups／netiq／groups／prtg／mail／ai／schedule／dispatch；storage 與 admin-account 不可跳過，
  ad 僅在 `Auth.Provider=Stub` 時可跳過，其餘可跳過、可逆。
  「完成」全部自動判定（讀現成 store，不新增探測邏輯）、「跳過」由使用者手動決定
  （`SetupWizardStateStore`，blob `setup_wizard_state`）。步驟清單不含規則版本——規則庫由
  RuleBootstrapper 啟動時自動就緒，使用者無事可做。
- **「處理人員與派工」步驟（dispatch）**：完成條件是 `DispatchReadinessService` 的 `no-pool`、`host-group-no-pool`、`auto-dispatch-off` 三項都通過，而且不是每台啟用主機都沒有群組（`host-no-group` 的台數等於啟用主機數時也列為缺項；只有部分未分組不擋），精靈不另寫判定；
  還缺的項目放在該步驟的 `missing`，逐項顯示就緒檢查的說明與連結。自動派工由管理員按「開啟自動派工」才開（讀取設定、改這一欄、儲存），旁邊「先看會派出哪些」連到待派清單。
  跳過後不再評估（候選人快照要查進行中的單與每人可見主機，而狀態端點每次管理員開頁都會讀），取消跳過才重新判定。
- **步驟版本**（`SetupWizardState.StepsVersion`，目前 3）：加步驟時升版。升級當下已完成（以該站台當時的步驟清單判定；AI 設有位址就算完成，因為此時還沒有探測結果）或已隱藏精靈的站台，
  自動略過新增的步驟、不再出現提示；做到一半的照常列出。
- **AI 步驟不等探測**：`GET api/admin/setup/status` 只回**上次探測結果**並在背景更新（AI 不通時探測要等逾時，每分鐘第一個開管理頁的人不該為此等待；首次載入尚無探測結果時，AI 步驟的 `checking` 為 true、畫面顯示「檢查中」並每 3 秒（背景請求）重抓一次狀態、最多 5 次，取得結果後依結果更新：表單沒被動過就整頁重畫，使用者已改過 AI 表單欄位時只更新該步驟的徽章與說明、不清掉輸入；5 次仍沒有結果時徽章改為終態「尚未取得結果，請重新整理」），不阻塞回應；
  精靈 AI 表單的「儲存並測試」與設定頁的「測試連線」走明確的同步探測 `POST api/admin/setup/ai-probe`（不看快取、等結果，逾時 10 秒，`[SkipDataVersionBump]`、不寫稽核）。
- **郵件步驟**：「測試寄信」成功且四種通知觸發（執行摘要、每日、每週、即時）都沒開時，代勾「啟用郵件通知」與「執行摘要」，不自動儲存；
  同一張表單只代勾一次，使用者取消勾選後再測試不會勾回。設定頁不代勾。
- **不進側欄**：入口在操作說明書清單第一項（type=link 導引卡，見 §9.9c）；直接輸入網址也可達。
  全部步驟達終態（`allSettled`）後可勾「隱藏教學文件裡的精靈入口」（隱藏只影響清單入口，
  `/setup` 本身仍可用）。
- **版面**：頂部整體進度（n/11＋進度條）＋垂直 checklist（狀態圓點＋標題＋detail＋
  「前往設定」「跳過此步」）；聚焦步驟寫入 `location.hash`（`#step-{id}`）深連結；「前往設定」
  帶 `?from=setup`，目標頁（`layout.js` 共用）顯示可關閉的「返回初始設定精靈」提示列。
- API：`GET api/admin/setup/status`、`POST api/admin/setup/ai-probe`、`POST api/admin/setup/skip/{stepId}`（未知／不可跳過的
  stepId 後端直接忽略，前端不顯示按鈕只是第一道）、`POST api/admin/setup/hidden`（走稽核）。

### 9.9e `/admin/prtg` PRTG 維護（`Maintain`）

PRTG 整合的**靜態設定、唯讀狀態與同步／回填的啟動入口**都在這一頁（模組規格見 docs/PRTG-SPEC.md）。
排程作業頁只顯示動態狀態、進度與執行中的停止鈕；不提供同步／回填啟動按鈕。
**總開關與夜間數值取數範圍是兩個欄位**：保守策略下範圍不適用，仍可啟用 PRTG 擷取。
頁首「啟用準備」讀取已儲存設定、最近一次環境探測與結構同步、PRTG 規則、每日排程狀態與數值快照（七項；數值快照在保守策略下停止、超過 6 小時沒有成功取樣，或近 24 小時取樣不足的小時達 6 個時為待確認，附「到鏡像狀態查看」），逐項指向下一步。
每項開頭為「已確認」「待確認」（附下一步）「無法確認」（讀取失敗，附「重試」只重讀那一項）或「讀取中」（`undefined`＝讀取中、`null`＝讀取失敗）；已儲存設定讀不到時整段寫「無法確認已儲存設定」附「重試」。總結句分列「尚有 N 項需確認」「N 項無法確認」「N 項讀取中」。
環境探測另分「探測中」「站台啟動後尚未執行」。PRTG 未啟用時「數值快照」為待確認（下一步「先啟用 PRTG 擷取」），因為後端對未啟用回的是沒有警示。
指向本頁其他頁籤的下一步是 `#頁籤名` 連結（走 `bindTabs` 的 hashchange，與頁籤深連結同一條路徑），不是按鈕；指向其他頁面的是一般連結。
連線測試的結果只在連線頁籤就地顯示，一律是 `statusNote`（失敗 `role="alert"`；用未儲存表單值測試成功時附註請儲存後重測），不列入清單——重整就歸零的狀態不該當成常駐項目。
七項皆確認後下方出現**「最近一次排程驗收」**三項（判定集中在 `core/prtg-acceptance.js`，畫面只排版；`undefined`＝讀取中、`null`＝讀取失敗）：
① 最近一趟**排程**取數的 PRTG 結局為 `success`（`GET api/admin/schedule/status` 的 `prtgLastScheduledDay`，立即執行不計入；後端只看最近幾天已結束的排程執行，沒有時顯示「最近沒有已結束的排程執行」，不算通過；結局用詞與執行總表徽章同一套；「檢視該趟執行」以 `/runs?run=<runId>#list` 直接開該趟執行詳情）；
② 取數結束後 AI 待補歸零且上次 AI 執行沒有失敗（`lastRunSuccess` 是行程內狀態，站台重啟後為 null 不算失敗；AI 未設定顯示「不適用」、`backfill-pending` 顯示校正中）；
③ 快照最近 24 個完整小時中有目標的小時品質達標 ≥75% 且最近一個完整小時有成功快照（沒有目標顯示「無資料」，不算通過；「品質達標」＝`databaseUsableValues`，與鏡像狀態頁快照表「品質達標列／目標」欄同一個數，快照寫入筆數另列一欄）。
結果的字：通過「已確認」；取數或 AI 執行中、啟動後校正中「進行中」；還有待判讀且沒在跑「待補」；取數不成功、上次 AI 沒有正常結束、快照未達標「未通過」；讀取失敗「無法確認」附「重試」；另有「不適用」「無資料」「讀取中」。
三個來源都只在載入時讀一次，段內「重新確認」鈕重抓三者。
全項確認也只表示設定與最近一次結果，資料涵蓋另見就緒度與使用效果；逐步劇本見 docs/PRTG-SPEC.md §13。

六個頁籤（`ui.js` 的 `bindTabs`，非作用中頁籤初始 HTML 自帶 `d-none`）。
`bindTabs` 的 `{ hash: true }` 選項讓切換同步網址 hash（`history.replaceState`，
不塞瀏覽歷史）、進站時依 hash 啟用對應頁籤；校準匯出與資料搬運藏在第四個頁籤裡，跨頁指路需要直達：

- **連線**：連線設定（認證方式三選一：API token／帳號密碼／帳號＋passhash）。
  未填位址或認證就在「擷取參數」啟用 PRTG 時，存檔被擋且訊息指回本頁籤。
- **擷取參數**：獨立的 **「啟用 PRTG 擷取」開關**控制 `PrtgEnabled`；夜間數值取數對象下拉控制 `PrtgValueFetchScope`，即使關閉 PRTG 仍保留上次範圍。保守策略下範圍不適用，下拉停用但開關可操作。
  值的語意與存檔規則見 docs/PRTG-SPEC.md §3a；選「觸發主機＋指定清單」才顯示主機名稱輸入框，
  「估算規模」鈕呼叫 `prtg-fetch-scope/estimate` 顯示該模式一晚要抓幾個 sensor、超過門檻提醒但不擋存（快照估算行——目標數、每日列數、保留期總列數——**只設一次**且放在 `triggered` 早退之前，否則 `triggered` 模式看不到快照估算），
  關閉 PRTG 或使用保守策略時隱藏估算按鈕；舊請求 `scope=off` 仍由後端拒絕）、
  **取數策略下拉**（緊接首欄之後；`PrtgFetchStrategy` 保守／激進，語意見 docs/PRTG-SPEC.md §3b；旁附 popover 說明兩者差異與每日 PRTG 負擔；選到激進時在下拉下方顯示一行提醒：先用保守觀察快照耗時與失敗數、看到快照間隔被自動拉長就切回保守）、
  忽略 SSL、逾時（說明文字建議激進或回填時設 120 以上）、併發（1～8，說明文字建議保守 2／激進 4）、回填天數、保留天數、sensor type 白名單、
  **sensor type 分類補充對照**（多行 `type=分類[:語意]`，popover 說明合法分類與四個語意代碼、下次結構同步生效、會影響資源守門偵測；語意見 docs/PRTG-SPEC.md §2、§7、§9b），
  **資源守門不在這一頁**——它同時節制 NetIQ 取數與 PRTG 擷取兩路，設定在
  「設定 > 資源守門」頁籤（§9.9b），此處只留一行指路連結。
  連線與擷取參數**各自一顆儲存鈕**，都走同一個專屬端點但**只送自己頁籤的欄位**
  ——端點是「有送才更新」，多送會把另一個頁籤的值一起覆寫。
  「測試連線」在連線頁籤，用表單目前值試連，**並帶上擷取參數頁籤當下的逾時與忽略 SSL**
  ——兩者分屬不同頁籤，不帶會讓測試結果與存檔後的實際行為分岔（秘密欄留空皆 fallback 已儲存密文；
  連線失敗回 `success=false` 就地顯示，不當系統錯誤）。
  存檔走 **`PUT api/admin/settings/prtg` 專屬端點**，只寫 PRTG 欄位——
  刻意不走整包設定更新，那會在「讀取到送出之間」覆蓋他人的改動
  （整包更新中的 PRTG 欄位因此一律可空、有送才更新）。
  `PrtgRetentionDays` 受「不可大於歷史資料保留天數」約束，前端先提示、後端仍驗一次，
  且該檢查以 **effective 值**（未送就取已儲存值）比較，否則只調小歷史保留天數時上限會失效。
  **監看範圍（可選縮圈）**整卡在擷取參數表單之後（獨立表單，不得巢狀在參數表單內），Bootstrap collapse 預設收合，
  展開狀態以 `ui.js` 的 `bindRememberedCollapse`（`localStorage` 鍵 `lf.collapse.prtg-monitoring`，讀寫皆 try/catch）記住，整個標題列可點；
  同頁籤只有「儲存」一顆實心主要按鈕（DESIGN-SYSTEM §6b）。
- **鏡像狀態（數值缺口補抓框）**：在「擷取紀錄」之前一個獨立框「數值缺口補抓」（docs/PRTG-SPEC.md §3d），資料來自 `prtg-mirror` 回應的 `valueGapFill`（與排程作業診斷匯出的 `prtgValueGapFill` 同一個組裝點 `PrtgValueGapFillStatusProvider`，不各算一份）。
  第一行是狀態徽章加「狀態詞：原因」：運作中（success）、準備中（剛啟動尚未檢查，neutral）、未運作（未啟用、連線設定不齊、白名單為空，neutral）、暫停（其餘，warning）；暫停時附起始時刻，請求失敗與拒絕存取另附「目前每 N 分鐘再試一次」；
  第二行「待補 N 個缺口（最近掃描：時刻）」，尚未掃描顯示「待補：尚未掃描」；第三行近 24 小時（詢問時刻 ≥ 現在 − 24 小時）補回與確認無資料的個數、停止回報顆數；
  待補超過 1,440 時多一行「量大，建議改用歷史回填」與以每分鐘 1 個估計的時數。全部 `textContent`。頁面不輪詢這個框，隨使用者重載鏡像狀態更新。
- **鏡像狀態**：**「同步結構與對應」的入口與上次結果**（docs/PRTG-SPEC.md §5a；
  執行中每 3 秒輪詢，結束後自動重載本頁的鏡像統計；從未執行過顯示「尚未同步」，成功時在時間後標來源「（夜間取數）／（手動）」；
  未啟用時本入口按鈕閘住並指路，見 docs/PRTG-SPEC.md §5a）、
  **停止鈕**（只在同步執行中出現；上次同步未成功時，狀態文字要說出「鏡像可能不完整，
  夜間取數會重新同步」——只說失敗不說後果，使用者不知道該不該自己重跑）、
  已對應／未對應主機數與監看感測器數（主機口徑，不顯示 PRTG 全站裝置數，docs/PRTG-SPEC.md §1）、各類資料最新時間點（含一行**數值快照**：最近成功時間、sensor 數、生效間隔；退避中以 `lf-text-alert` 標示並寫出連續失敗數；前置條件不成立時附「目前暫停：原因」）、白名單覆蓋量級、主機對應摘要、
  **衝突清單（分頁，走 `core/ui.js` 既有的 `renderPagination`）**、人工對應清單與指派入口、
  **IP 排除清單**（見 docs/PRTG-SPEC.md §4b）。
  衝突清單每列標示型別徽章：**IP 對多主機**（要從候選主機中挑一台）與名稱退路的 **hostname 多主機**（PRTG-SPEC §4），指派 modal 依型別分岔——
  不同衝突要做的事不同，混在同一個介面會讓人選錯。
  指派用的主機（衝突批次指派下拉、無候選主機時的指派 modal 下拉、指定主機回補勾選清單）一律伺服器端搜尋：
  `GET api/admin/hosts?query&status=assignable&pageSize=50`（`assignable`＝啟用且未合併），輸入後 250ms 送出、慢回應以請求序號丟棄（`core/ui.js` 的 `createHostSearcher`）；
  回補勾選清單只列本次命中（最多 50 台）與已勾選者，超過時提示縮小條件。
  摘要下方是**未對應主機**清單（主機、IP、原因；原因為衝突時附「到衝突清單處理」），每列「指派 PRTG 裝置」開依主機指派 modal
  （主機唯讀、搜尋框預設帶主機 IP、結果最多 20 筆可選、超過時提示縮小條件），0 台顯示「全部主機都已對應到 PRTG 裝置。」；
  其後是預設收合的「名稱不一致（主機名稱可能已變更）」，0 筆整區隱藏。PRTG 端有、主機清單沒有的 device 不列。取數與規則仍只認 `ok` 的對應。
  指派／排除／移除**寫入後同步重算當日對應**，否則那一列要等隔天夜間批次才消失，看起來像沒生效；
  重算失敗只回警告不讓操作失敗（人工對應本身已寫入，回報整體失敗會誘使管理者再按一次）。
- **環境探測**：包含環境探測、**數值資料就緒度卡**（`GET api/prtg/value-readiness`，四類 sensor 依不足原因分組計數，PRTG-SPEC §6、§9b）、**校準數值匯出**（§9.9f）、**資料搬運（開發用）**
  （docs/PRTG-SPEC.md §10）。探測卡有「驗證小範圍資料流」與「完整環境探測」兩個入口；前者只選一台已對應主機的一顆 sensor、一天歷史值，沿正式路徑寫入並讀回，後者唯讀檢查全站結構。兩者背景執行、共用停止與狀態，前端每 2 秒輪詢，輸出以 `<textarea readonly>` 呈現
  （頁籤本身就是入口，卡片不另設收合）。探測成功後同一份輸出接著印「站台對照」（取數範圍試算、範圍內實測、守門目標偵測，
  docs/PRTG-SPEC.md §6），因此探測比環境步驟本身多約一分鐘。
  **與歷史回填互斥**——都會打同一台 PRTG，任一執行中時另一個拒絕啟動。

API：`PUT api/admin/settings/prtg`（PRTG 專屬更新）、
`POST api/admin/settings/prtg-test`、`GET api/admin/settings/prtg-mirror`、
`GET/PUT api/admin/settings/prtg-manual-map`、`DELETE api/admin/settings/prtg-manual-map/{deviceObjid}`、
`POST api/admin/settings/prtg-probe/start`、`POST api/admin/settings/prtg-probe/data-flow/start`、`GET api/admin/settings/prtg-probe/status`、`POST api/admin/settings/prtg-probe/cancel`、
`GET api/admin/settings/prtg-export` 原生串流下載；診斷分片 API 為 `POST api/admin/settings/prtg-import-transfers`、`GET .../{transferId}`、`PUT .../{transferId}/chunks/{ordinal}`、`POST .../{transferId}/complete` 與 `POST .../{transferId}/abandon`。舊 `POST api/admin/settings/prtg-import` 回 410，不綁定 multipart 本文。Maintain 加全站主機可見範圍為必要條件；分片、驗證及下載重查來源／範圍。匯入只写隔離工作表，細節及清理契約見 PRTG-SPEC §10。
排程作業頁只輪詢 §9.10 所列的同步／回填狀態與停止端點；歷史回填的啟動仍從 PRTG 維護頁進入。
本頁載入欄位時仍 `GET api/admin/settings` 讀整包（順便取歷史保留天數供前端提示）；
「不走整包」指的是**寫入**——讀整包再改再回寫才是會覆蓋他人改動的形狀。

### 9.9e-1 PRTG 快照診斷、趨勢規則試算與使用效果（`Maintain`）

- **快照診斷**：鏡像狀態頁以持久嘗試／寫入計數加上 `PeriodStart` 索引的 SQL 聚合，診斷最近 24 個完整小時已落盤的 quality 與 coverage；不呼叫 PRTG。一輪快照的嘗試與成功批數在記憶體累計、輪末（含取消）一次寫入診斷 blob，輪中途查看時本輪的計數尚未出現。狀態欄寫「正常」「歷史值補足」「未達標」「資料未知」（另有「無目標」「已停止」）；「原因」欄把儲存的原因碼換成中文說明（`PrtgSnapshotAlert.ReasonLabel`，儲存的鍵不改）。
  「正常」（狀態 `healthy`）＝快照回報的寫入列數與資料庫該小時的可用列數都達到目標數，且有成功批、沒有寫入失敗或略過；依兩個計數判定，不逐顆核對。兩個計數互相把關：資料庫以感測器加小時為唯一鍵，不會重複計數；快照只收本批要求的感測器，不會算進無關的列。系統健康 `GET api/health/detail` 另呈現最近兩小時摘要（資料庫探測失敗時回最小 Down DTO）。
  待寫檔無法使用時小時狀態為 `stopped`（名稱「已停止：待寫檔無法使用」，目標數顯示「未知」），不顯示「無目標」；系統健康 PRTG 快照卡在保守策略下 `stopped`、`no-recent-success`（目標非空卻超過 6 小時沒有成功取樣）或 `low-sampling`（「取樣不足」：近 24 小時成功輪數不足或站台未執行累計達 6 小時，docs/PRTG-SPEC.md §3b）時警示並併入整體狀態，判定單一入口 `PrtgSnapshotAlert.Evaluate`；徽章文字與原因一併顯示。
- **指定主機回填**：可選主機與日期區間，先預覽資料量與估計請求數，再開始、查詢或停止；只補數值，不追溯建立舊日 finding 或交辦。
- **數值趨勢規則試算與啟用**（規則頁 §9.7）：四條趨勢規則（磁碟、記憶體、CPU、Ping）共用停用草稿唯讀試算，窗口 1–730 個已完成日，每頁列「完成日 × sensor」配對，
  結果含就緒、排除原因、預期命中、目前值與單位；不含問題靜音與實際派工、不寫業務資料。啟用與儲存由後端檢查至少一顆就緒且語意相符的 sensor（PRTG-SPEC §9a）。
- **使用效果**：`GET api/prtg/effectiveness` 預設最近 30 天、最多 366 天；分開統計 PRTG finding、PRTG 獨立主機日、案件、交辦、已回覆、已抑制、靜音 profile、佐證主機日，
  以及按規則代碼分列的「標記誤報／已處理」小表（分母是已標記的 PRTG 問題，全為 0 時顯示「尚無標記」）。各指標口徑不同，不構成轉換率。
  每張指標卡的口徑定義收在標題旁的 `?`。算不出來的值顯示「—」（資料不足不等於 0），原因只在指標下方寫一次「部分分析內容缺漏或超過上限，抑制與佐證未計」（回應的 `limitations`，內容齊全時為 null、該行不顯示）。
  **通知處理狀態**卡（可見主機的 PRTG 通知意圖，`api/prtg/operations`）在此頁籤末尾：通知列主列只寫主機名、日期、狀態（作業版本列寫種類、開始時間、狀態），編號與設定／範圍版本收在各列的「診斷明細」；主機名由後端在可見範圍內補。

### 9.9f 校準數值匯出（PRTG 維護頁「環境探測」頁籤，`Maintain`）

這是 §9.9e 第四個頁籤裡的一張卡，不是獨立頁面——內容與 PRTG 高度相關，
獨立一個選單項只會讓側欄變長。`/admin/calibration` 路由**保留為永久轉址**到
`/admin/prtg#probe`，舊書籤與操作說明書的連結不致 404。API 需 `Maintain` 且持有 `ViewAll`（校準涵蓋全站資料，
結論要可重現，不依檢視者的可見範圍變化）。

本卡檢查門檻校準資料量，並匯出同一範圍的統計供分析；資料量判定與規則啟用條件（PRTG-SPEC §9a）分開，取得匯出檔不會啟用規則。**本卡沒有可儲存的設定欄位**；正式規則門檻走規則維護頁。摘要與完整匯出使用相同完整範圍，超出記憶體、輸出或一致性擷取限制時明示拒絕，不截斷資料後宣稱成功；唯一例外是殘留判定的回看歷史：資料量太大時只納入最近的資料，卡片寫明算到哪一天（PRTG-SPEC §11）。

- 四張卡對應四個校準項：PRTG 值型基線、PRTG 規則門檻、數值取得量級、殘留判定門檻。
  卡片只顯示 `prtg-calibration.js` 標籤表列出的 KeyMetrics 鍵，後端新增鍵要同步加標籤；比例值以 0～1 顯示，標籤註明「（0～1）」。
  殘留判定卡的四個容量揭露列（「歷史只納入 … 起」與三種未判定／略過筆數）值為零或空時不顯示，有排除時才出現。卡片 DOM id 與 `cardKey`（`triggered-fetch-magnitude`）是內部識別名，不隨標題改名。
  每張顯示**目前累積量**、**狀態徽章**（不足／可用／充足／無法取得）、
  **門檻現值**、**補充說明**。說明一律帶實際數字（目前值與所需值，例如「還需要約 N 天」），
  不寫空泛的「資料不足」。
- 判定是重查詢，**按「重新計算」才跑**，頁面載入不自動執行。判定失敗時說明與「重試」放在按鈕列下方的整寬區塊（`#calibration-empty`），
  按鈕旁的狀態列清空、四張卡收起，「重新計算」位置不變；重新計算或重試成功後清掉。容量失敗（資料量超限，或資料庫不支援一致性讀取等環境原因）的回應是固定白話說明，
  狀態與匯出各一句（匯出另指向「只匯出摘要」與診斷資料搬運），原文只進記錄檔。
- 分母為零一律判「不足」——「什麼都沒量到」不得被當成「量到而且全部達標」。
- 匯出閘門：四項全部達「可用」以上才解鎖；未達標需勾「仍要匯出」覆寫，
  覆寫照樣寫稽核且 detail 標記。下載走 **fetch + blob**，
  不用 `location.assign`（後端擲驗證例外時使用者會看到整頁 JSON，錯誤訊息就消失了）。
- 匯出檔為自描述 JSON（UTF-8 無 BOM），含四項判定摘要、四個資料集與三個摘要資料集（docs/PRTG-SPEC.md §11）。
  匯出區有「**只匯出摘要**」勾選框（預設不勾），勾選時匯出網址加 `&detail=summary`，網址只在一處組；匯出鈕前方顯示大小提示「完整匯出約含 N 列逐日資料、約 M MB」，M 以每列約 300 位元組估算，只在繪製卡片時設一次。
  **殘留判定資料集只輸出統計形狀，不含任何帳號名稱。**
  值型基線是 per-sensor **每日聚合**，需要原始 hourly 時走 PRTG 維護頁的資料搬運。

API：`GET api/admin/calibration/status`、`GET api/admin/calibration/export`
（`override=true` 為覆寫匯出、`detail=summary` 只匯出摘要）。門檻定義與資料集內容見 docs/PRTG-SPEC.md §11。

### 9.10 `/runs` 排程作業（`DevMonitor` 或 `Maintain` 任一）
- **版面骨架**：三張等寬**等高**狀態卡（取數執行／AI 分析／PRTG，`.lf-run-status-grid`，
  ≤991px 疊直）在上，四個頁籤（執行總表／異常彙總／執行紀錄／**排程設定**）在下，
  與 `/admin/prtg`、`/admin/netiq`、設定頁「頁籤置頂 → 平行卡片」同一套骨架。
  排程設定自成一個頁籤，與即時狀態卡分離。
  - **`#runs-tabs` 與四個 `[data-panel]` 必須是同層手足**（`bindTabs` 用 `tabsEl.parentElement`
    找面板）；天數工具列插在中間不影響，切到「排程設定」時由 `runs.js` 整組隱藏。
  - **三卡等高**由 grid `align-items: stretch` 達成，**不寫死 `min-height`**——寫死的話內容一改就要回頭調數字。
    按鈕列 `.lf-run-actions` 跟在內容後面、不貼卡底（動作靠近它作用的資訊）：空白留在卡片最下方，不夾在內容與按鈕之間。
  - **鍵值列**（`.lf-kv`）標籤固定寬、值緊跟其後靠左（DESIGN-SYSTEM §8.4a）；PRTG 卡「結構同步」的值分「時間（來源）」「已對應／未對應主機」兩段，窄卡片換行時整段換。
  - 進度軌區塊**預留固定高度**（`.lf-run-tracks`，雙軌用 `--pair`、單軌用 `--single`）：
    狀態卡每 3 秒重繪，進度條出現／消失時版面不得跳動（`互動-排程作業-輪詢穩定` 情境以執行中資料量測兩個輪詢週期內卡片座標與高度不變）。
  - PRTG 回填輸出**預設收合**：它是全頁最高的單一元素，展開著會把那張卡撐得比另外兩張長一倍。
  - 標籤／值成對用 `.lf-kv`；進度條高度與窄輸入框寬度用 `.lf-run-progress`／`.lf-input-narrow`，
    頁面內**不留 inline style**。
  - **無 `Maintain` 時設定改唯讀而非整塊隱藏**：動作類按鈕隱藏、輸入控制項 `disabled`＋頂端一行說明。
    整塊藏起來會連「目前設定是什麼」也看不到，而那正是 `DevMonitor` 需要的資訊。
  - **沒有 `Maintain` 不送 Maintain 端點**：PRTG 設定（`/api/admin/settings`）、PRTG 結構同步狀態、PRTG 回填狀態三個端點都要 `Maintain`；沒有時 `runs.js` 不送請求
    （否則每次輪詢都被拒並各寫一筆被拒稽核），對應欄位改顯示「需要維護權限才能檢視」，PRTG 模組狀態沿用排程狀態的精簡投影（有資料才顯示）。
    `runs.js` 內所有 `/api/admin/` 呼叫都在能力判斷內，由守門測試依路由快照檢查。
- **結果語意**：主程序與 AI 各自顯示「正常結束」或「已停止」；缺省／null 結果顯示「結果未知」。正常結束只寫「上次主程序：正常結束（觸發來源，結束時間）」（AI 卡為「上次AI 分析：…」），旁邊的 `?` 寫「正常結束不代表 PRTG 與 AI 待補都做完」。AI 取消後拒絕 provider 晚到結果，保留完成紀錄及待補；目前版本的 Running workflow 在取消／例外時收尾，版本已更新者不覆寫。
- **停用主機與本機格**：總表主機＝啟用主機 ∪ 趟次回報的未登記主機；已停用的主機只有當天真的跑過本機分析才算入（`TotalHosts` 逐日計）；加入前又沒有任何紀錄的日子不列（見「執行總表」）。本機格狀態看本機階段（`Phases.local`），不看整趟：整趟含 NetIQ 與 PRTG 的錯誤，拿來當本機狀態會把沒出問題的本機算成失敗；該日只有不含本機階段的趟時視同沒跑本機；執行中與異常中斷以整趟為準；舊紀錄無階段資料時以整趟代表並標 `Legacy`。本機格是成功、有警告或已回補，而該資料日讀不到 Security 記錄檔（`LocalSecurityLogCheck`，§9.9b）時列「有警告」，`statusNote` 寫「讀不到 Security 記錄檔，登入與權限類事件沒有分析」（寫在狀態下面）；只看那一天的紀錄，過去的列不隨現在的設定變動；失敗、停止、執行中、未執行與已停用不動。站台主機在主機清單停用時略過本機日誌分析（權限檢查、保留清除與派工照跑；體檢以本機主機與本機分析紀錄為對象，同樣略過，體檢階段記為跳過並附原因，不寫警告；本趟沒有執行本機分析、或基準日沒有本機分析紀錄時也略過——體檢結果要掛在基準日紀錄上，掛不上「上次體檢日」就不更新，下一趟又整段重跑。判定唯一在 `AnalysisOrchestrator.LocalCheckupSkipReason`），判定收斂在 `LocalHostPolicy`，「全部」範圍預覽不含本機，指定它回驗證錯誤。
- **多窗口續跑**：排程趟的停止點是自己所屬窗口實例的 End（`RunRequest.WindowEnd`，相鄰窗口在交界處停，下一個窗口正常觸發；補跑趟維持 `CatchUpDeadline`）。**同一窗口續跑**（`ScheduleCalculator.RunToContinue`）：上一趟在窗口內提早結束且留下失敗或待補（`RunResume.Of`，直接從該趟結果算，含 NetIQ 失敗主機日、PRTG 待補裝置與失敗數值），距上一趟開跑與距窗口結束都滿 10 分時再跑一趟，同一實例最多 2 趟（計數讀執行紀錄 `WindowInstanceStart`，重啟不歸零）；留有 PRTG 待補裝置或失敗數值的趟另從結束時刻起算 10 分。上一趟**只留空資料待複查**（`RunResume.OnlyEmptyPending`）時改走複查規則：距上一趟**結束**滿 `EmptyRecheckGap`（60 分）、且距窗口結束仍有 10 分以上時再跑一趟（從結束起算：那一趟的空資料嘗試都發生在結束之前，此時一定全部滿間隔；從開跑起算的話，跑數小時的第一趟一結束就排複查、管線卻全部延後，白跑一趟）（時刻由 `ScheduleCalculator.NextEmptyRecheckAt` 唯一判定），這一趟可以是同一實例的第 3 趟（`MaxRunsWithEmptyRecheck`），里程碑寫「本趟為窗口內空資料複查」，NetIQ 計畫只涵蓋帳本有待重查的主機（`RunRequest.NetiqLedgerRetryOnly`；帳本讀不到時退回全部主機）——3000 台逐台掃缺漏日約 3 分鐘，複查趟不重掃。複查趟自己又留下失敗不再續跑。停止點在觸發當下決定，執行中修改窗口不影響本趟；PRTG 的同日沿用以日曆日為界，跨午夜窗口午夜後開跑的趟整段重做。被窗口結束或手動停掉、異常中斷、補跑與手動趟都不續跑；續跑趟走 `WindowNote`，不放大回望也不算補跑。趟首里程碑寫上一趟留下什麼（「續跑：上一趟 #N 留下 NetIQ 4 主機日／PRTG 30 裝置」）。每個窗口實例觸發一次，不看前一趟成敗；同日每趟的目標日都是昨天。本機與 NetIQ 依缺漏日只補未完成的主機日；PRTG 在同日最新統計的來源同步完整時沿用，不重打外部系統（PRTG-SPEC §3）；權限檢查、保留清除與派工每趟照常（體檢的略過規則見「停用主機與本機格」）。趟首里程碑寫「本趟為今日第 n 個執行窗口」，各路結束里程碑寫結果與數量；一趟的目標日在開跑時固定，跨午夜不變——跨午夜窗口（如 22:00→06:00）午夜後處理到的主機仍以開跑日的昨天為目標，隔晚才分析新的一天；要讓資料日當晚完成，窗口開始時間設在午夜後。
- **錯過窗口自動補跑（`AutoCatchUp`）**：站台停機錯過窗口時，窗口結束後 4 小時內補跑最近一個已結束的窗口一次，`Trigger` 仍是 `schedule`、算該窗口已觸發。補跑在窗口外開跑，不受窗口結束停止；它的停止點＝開跑時刻＋錯過窗口的長度（狀態卡與里程碑都寫出來）。本機與 NetIQ 的回望取缺口天數與常態值較大者。站台重啟造成的異常中斷，在窗口內由正常觸發補一次，仍受窗口結束停止。
- **異常中斷（重啟時關閉）**：站台啟動時取得執行鎖後，把本行程啟動之前開始、仍未結束的執行（取數與 AI 皆是）補一列結束紀錄並標 `Interrupted`，狀態顯示「異常中斷」（與「本行程沒有持有、卻逾 6 小時未結束」的異常中斷同一狀態；本行程仍持有的執行不論跑多久都顯示執行中，`BatchRunStatus.Compute` 的 `heldByThisProcess`），詳情多一則「站台重啟時發現此執行未正常結束」。拿不到執行鎖（另一個行程仍在跑）時整段略過。同一個排程窗口群組（`ScheduleCalculator.MostRecentWindowStart`）內第一筆中斷的排程執行不計入「已觸發」，因此窗口內或窗口結束 4 小時內會自動補跑一次；第二次中斷不再補，避免反覆崩潰時無限重跑。
- **狀態卡的續跑與停止點**：執行中的趟寫「本趟到 HH:mm 停止」與 `windowNote`（第幾個窗口、要接上一趟的什麼）。PRTG 進度軌在暫停時顯示「PRTG 回應異常，暫停中（第 N 次，約 X 秒後重試）」（`prtgResumeAt` 是絕對時刻，前端倒數），停損後顯示「PRTG 已停止本趟取數，N 台待補」；訊號只來自夜間管線，回填與結構同步不顯示。執行紀錄的「狀態」欄下面一行寫「仍待補：…」（`RunResume.Describe`）。
- **PRTG 待補評估與上一趟**：閒置時 PRTG 卡多兩列（執行中不顯示）。「待補評估」列出排程下次會自動補評估的天數與最早日期（有待補裝置時附台數；只有昨天的裝置待補、沒有待補評估日時也顯示台數），並指路「立即執行回望 N 天」可立即補；「上一趟」列出最近一趟取數第一個非成功日的結局與原因，原因為「規則庫沒有啟用中的 PRTG 規則」時附「前往規則維護」連結。資料來自 `GET status` 的 `prtgPendingDays`／`prtgPendingDevices`／`prtgLastIssue*`（`SchedulerHostedService.PrtgRunHealth`，一次讀最近 8 天執行紀錄）。
- **PRTG 停用指引**：只向 Maintain 顯示維護入口，啟用方式是「擷取參數」勾選「啟用 PRTG 擷取」並儲存。保守策略的數值範圍選單不作啟用開關；停用時排程擷取／回填不跑，維護者仍可手動同步結構（這句收在提示的 `?` 裡）。
- **三張卡各自承載什麼**：
  - **取數執行**：本機與 NetIQ 兩條軌、最新訊息、立即執行／停止。
  - **AI 分析**：待補件數、閒置原因、背景補跑窗口、立即補跑／強制重新分析。
    **沒有啟用開關**——AI 服務設定好就一律啟用（見下方「AI 跟隨取數」）。
  - **PRTG**：模組狀態（啟用時一併顯示生效的取數範圍；未啟用時附連結指向維護頁「擷取參數」）、
    結構同步摘要、每日擷取軌、歷史回填軌與停止狀態（回填狀態從未回填過顯示「尚未回填」，初值「載入中…」）。啟動「同步結構與對應」與「歷史回填」的
    操作入口在 PRTG 維護頁；本頁只保留執行中的停止鈕與前往維護頁連結，見 docs/PRTG-SPEC.md §5a。
    模組狀態與閘只在頁面載入時讀一次設定——在另一分頁改了開關，本頁要重新整理才會跟上；
    點擊時有第二道檢查、後端有第三道，所以不會誤送，只是反向（剛啟用、本頁仍灰）要重整。
    這張卡**刻意沒有「最新訊息」列**：狀態 API 的 `latestMessage` 是整趟共用的最後一行，
    取數卡已在顯示，再放一次只是重複；PRTG 分路的輸出看執行詳情（每行有 `[PRTG]` 前綴）。
- **動作鈕互斥**：執行中只顯示「停止」，閒置只顯示啟動類（立即執行／立即補跑 AI／強制重新分析），
  以 `d-none` 切換而非 `disabled`——兩顆並排時使用者得自己判斷哪顆有效，灰掉的鈕仍佔位、讀起來像壞了。
  PRTG 卡不提供同步／回填的啟動鈕；同步與回填的停止鈕各是獨立一顆，只在各自執行中出現（見下方「停止鈕」）。
  沒有 `Maintain` 時永遠隱藏，輪詢不得把它翻出來。
- **互斥判斷跨卡，不只看自己那張卡**。AI 卡兩顆啟動鈕的隱藏條件是三個因子的 OR：
  1. AI 自己執行中；
  2. **取數排程執行中**——此時待補會被 AI 的資料完整性閘門擋住，補跑只是空跑一輪，
     而「強制重新分析」更會在當日資料還沒到齊時整批重標重跑。後端 `POST ai-run` 同步擋下回 **409**；
  3. **AI 服務未設定**（`IWebAiService.Available`）——按了什麼都不會發生。後端回 **400**。
  兩顆都被藏起來時，按鈕列內顯示一行說明取代它們（未設定優先，其次才是取數執行中），
  說明**放在按鈕列容器內**：那一列若整個變空，三卡等高會塌掉。
  說明文字：未設定時指路系統設定頁；取數執行中時講明「AI 會自動跟隨取數進度判讀，結束後可手動補跑」。
- **取數狀態未知時不隱藏**（狀態尚未取得或該支請求失敗）。隱藏表達的是「暫時互斥」，
  未知就藏會讓人以為功能不見了，後端的 409 才是最後防線。
  這與下一條的 PRTG 三態**方向刻意相反**，不要把兩者統一。
- **PRTG 啟用旗標是三態，未知視同未啟用**：頁面啟動時狀態輪詢與設定查詢並行發出，
  設定回來之前旗標是「未知」。此時同步與回填兩顆鈕必須維持 `disabled`、點擊時的第二道檢查也要擋下
  ——這裡擋的是「功能未啟用」，放行會送出一個註定失敗的請求。判斷一律寫成「只認明確的啟用」，
  全檔每一個判斷點都要一致（包含輪詢寫入點與點擊時的第二道檢查）。
- **停止鈕防連點**：取數與 AI 的停止鈕送出期間停用（同頁其他動作鈕的既有慣例），
  否則第二下會拿到「目前沒有正在執行的分析」的錯誤紅字。
- **回填執行中的立即執行提示**：手動回填（full／selected）執行中時，立即執行 modal 的 PRTG 提示區多一行靜態提示
  （`#run-now-prtg-backfill-hint`：這趟的 PRTG 部分最多等 30 分鐘、NetIQ 與本機照常、可先在 PRTG 卡停止回填），
  依 `GET schedule/status` 的 `prtgBackfillWaiting`（不讀回填狀態端點：它對權限只及部分主機的維護者回 403）隨輪詢切換、開 modal 時重查一次；接續回填（tail）不提示。**不另開確認框**——modal 已有兩道 PRTG 確認。
- **強制重新分析的 modal 防護**：後端在 AI 已執行中時會先優雅停止當前執行再整批重標重跑
  （順序與理由見 `AiAnalysisHostedService.TriggerRunAsync`）。modal 開著時狀態輪詢不會關掉它，
  因此 modal 開啟期間偵測到 AI 由「非執行中」變成「執行中」就**停用確認鈕**並說明要關閉後重新確認；
  modal 內另顯示「目前由〈觸發者〉觸發的 AI 執行將被停止後重新開始」——要中斷誰的執行，使用者得先知道。
- **狀態卡的三條進度軌**：本機／NetIQ／PRTG 三路並行，各自一條互不覆蓋的軌
  （前兩條在取數卡、PRTG 那條在 PRTG 卡）。
  三路收尾各送一個完工訊號（`local-done`／`netiq-done`／`prtg-done`），
  收到後**保留該軌最後的數字並標記完成**（畫成滿格、文字「已完成 x / y」），
  **不清空**——清空會讓那條軌整個消失，使用者看不出那一路究竟跑完了沒。
  這是**執行中**的行為：整趟結束後三軌整組隱藏、狀態卡改顯示上次結局；
  PRTG 那一路抓了多少要看執行紀錄的 PRTG 欄位（`BatchRun` 的分路結構化欄位），狀態卡不保存上一趟的軌。
  `LatestActivity()` 跳過已完成的軌，單一告示因此仍會落回還在推進的那一路。
  沒有量化分母時（`total=0`）文字為「{軌別}　準備中…」，**必須帶軌別**
  ——三條軌長得一樣，只印「準備中」使用者無從分辨是哪一路。
  觸發式取數在等待分析結果的空檔回報累計已取 sensor 數，顯示
  「PRTG 觸發式取數　已取 N 個 sensor（等待分析結果）」。
  phase 字面值**集中在 Core 的 `RunPhases`**（Core 送出、Web 分派、前端標籤三層共用同一份；
  前端對照表的完整性由 `RunsPageUiTests` 以反射逐條核對——漏補文案時畫面會印裸 phase 給使用者）。
  一覽：`local`／`netiq`／`prtg-wait-sync`（等手動作業——同步或回填——結束，PRTG-SPEC §5a）／`prtg-sync`／
  `prtg-sync-devices`／`prtg-sync-sensors`／`prtg-sync-messages`／`prtg-values`／
  `prtg-triggered`；完工訊號 `local-done`／`netiq-done`／`prtg-done`；守門 `guard-paused`／`guard-resumed`；
  PRTG finding 就緒訊號 `prtg-findings-ready`（**不是進度**，必須顯式分支且排在 `prtg-` 前綴分支之前，
  否則會把 PRTG 進度軌的數字蓋成 0/0）；PRTG 日期範圍訊號 `prtg-date-range`（同樣不是進度，同樣要排在前綴分支之前：
  `done`＝本趟天數、`total`＝目前第幾天。回望多日時 PRTG 軌文字加「（第 i／N 天）」，AI 完整性閘門依它擋住整個範圍）。
  **結構同步三階段各自回報自己的 phase**（常數見 `PrtgFetchService`）：裝置階段的分子是已讀取列數、
  分母取 PRTG 回應的 `treesize`（缺這個欄位時分母 0，畫不定進度但分子照走）；感測器與狀態變更階段逐裝置查詢，
  分子分母是**台數**（取數範圍超過 500 台、感測器改走全站分頁時只有起訖兩點，PRTG-SPEC §3c）。
  少了這三個 phase，從進入 PRTG 到觸發式取數之間整段只有一次 `prtg-sync (0,0)`，
  「剛啟動」「結構同步跑四十分鐘」「卡死」在畫面上完全一樣。裝置階段（與感測器的全站分頁模式）每滿 5 頁另寫一行執行輸出，
  各階段完成時另寫耗時與跳過的重複列數。
  PRTG 卡的同步入口旁有**停止鈕**，只在同步執行中出現（與維護頁鏡像頁籤同一組端點）。
- **首次載入不慢半拍**：狀態查詢與 options／ai-status／settings 同時發出，
  不等那三支回來；頁面狀態文字初值為「載入中…」而非空白
  ——否則進站會先看到「沒有執行中」，過一下才跳出執行中。
- **資源守門暫停中**：`status.pausedReason` 有值時狀態卡顯示短徽章，含 sensor 與數值的說明
  出現在同卡的「最新訊息」列與執行詳情（機制與取捨見 docs/PRTG-SPEC.md §12 可觀測性）。
- **PRTG 認證狀態**（`prtgCredentialState`：`ok`／`not_configured`／`undecryptable`）：`GET api/admin/schedule/status` 與整包設定（`SystemSettingsDto`）都帶，值來自 `PrtgClientFactory.CredentialState(settings)`，是前端判斷 PRTG 憑證可不可用的唯一來源（只有狀態，不含憑證內容）；前端不再用 `prtgHas*` 布林自行推斷。已啟用但狀態為 `undecryptable` 時，PRTG 卡的模組狀態寫「已啟用（憑證無法解密）」（不再說數值取數對象），並顯示黃字提示「PRTG 認證資訊無法解密（金鑰檔與資料庫不相符）」，有維護權限者附連到 PRTG 維護頁「連線」的連結；立即執行判斷「連線已設定但擷取未啟用」時，`not_configured` 與 `undecryptable` 都視為未設定。夜間管線、回填、結構同步與探測在閘門處就停下，不送任何請求。
- **執行紀錄分欄**：列表與執行詳情各有「本機／NetIQ／PRTG」三欄
  （各為「分析 n（失敗 m）」與 PRTG 狀態徽章＋sensor 數＋觸發主機數），
  執行總表每日列另加一格 PRTG 狀態徽章（`PrtgOutcome` 五值：`disabled` 未啟用或憑證不可用／`success`／`no_output` 無產出／
  `partial` 結構同步成功但有 sensor 失敗／`failed` 結構同步失敗；取消執行時為 null）。
  取數趟的範圍放 `BatchRun.Scope`（`full`／`local`／`netiq-hosts`，舊紀錄與 AI 趟為 null）：執行詳情都顯示，清單的觸發來源只標範圍縮小的趟次。
  `disabled` 的原因放趟次層 `BatchRun.PrtgOutcomeNote`（`PrtgDailyPipeline.DisabledReason`，早退沒有逐日統計，所以不放 `PrtgDays`）：「PRTG 未啟用」、「尚未設定認證資訊」（位址或目前認證模式的憑證沒填完整）、「憑證無法解密，請到 PRTG 維護頁重新輸入」（金鑰檔與資料庫不相符）。執行紀錄列表與執行詳情的 PRTG 欄在徽章旁直接顯示原因文字（執行總表的資料日列在原因與徽章同義——「PRTG 未啟用」——時不重印，其他原因照印），總表日期列的徽章提示與診斷匯出（`abnormalRuns[].prtgOutcomeNote`，經文字遮罩）也帶；舊紀錄為 null。
  「sensor N」是目標數扣掉失敗數，另附觸發主機數；**保守策略**（`BatchRun.PrtgStrategy`＝`conservative`）夜間不逐顆取數，清單與詳情的 PRTG 欄只顯示狀態徽章，
  執行詳情「PRTG 逐日」表的觸發主機／目標 sensor／失敗 sensor 顯示「—」，原因（數值由快照供應）收在「PRTG 逐日」旁的 `?`，逐日「說明」欄不寫「數值由快照供應」；舊紀錄（null）照舊顯示數字。
  逐日「說明」欄：整趟共用階段失敗時寫出是哪個階段（`PrtgDailyPipeline.StageFailureNote`），完整訊息逐條進「重要紀錄」（「PRTG 擷取階段失敗：…」）；
  沿用之後的主機對應時註明「沿用 YYYY-MM-DD 的主機對應」（docs/PRTG-SPEC.md §4）。執行總表資料日列的 PRTG 說明不含例行的兩句「數值由快照供應」「沿用本日 HH:mm 的結構同步」，拿掉後沒有字就不顯示。資料來自 `BatchRun` 的分路結構化欄位；
  總表每列的 PRTG 徽章是該列資料日的結果：有逐日統計（`BatchRun.PrtgDays`）的執行取該日那一筆的結局（逐日欄位全部顯示在執行詳情的「PRTG 逐日」表，表頭「資料日」）；舊紀錄取資料日隔天開跑的那一趟（一趟取數處理的是前一天）；有逐日統計但不含該日的執行不套舊規則。沒有任何趟處理過的資料日顯示「—」，提示「這個資料日沒有 PRTG 處理紀錄」。
  **舊紀錄那些欄位為 null，畫面顯示「—」**，與「數字是 0」語意分開
  （0＝跑了但沒抓到，null＝這一路沒有產出）。總表主體仍是主機×日，
  **不為 PRTG 另闢一區**——PRTG 沒有主機日語意，硬拆會做出一張空表。
- **異常彙總的欄位是「執行站台」不是「影響主機」**：那一欄的來源是 `BatchRun.HostName`
  ＝跑批次的站台，不是被分析的主機。標成「影響主機」會讓人把站台名誤讀成出問題的主機。
  判斷個案或通案看「影響趟數」（去重 RunId）。`GET errors` 回 `{ groups, failedWithoutErrorRuns }`；`minLevel` 為 `error`（預設）或 `warn`，其他值 400。
  `failedWithoutErrorRuns` 是狀態為 `failed`／`stuck` 且 `ErrorCount == 0` 的趟數：這種趟次沒有 Error 行，不會出現在分組裡，大於 0 時畫面顯示提示並連到執行紀錄。
  站台解析涵蓋開始時間早於期間起點的長跑趟次，只有趟次已被保留期清除才顯示「（未知）」。診斷行以不緩衝的 `BatchRunStore.ForEachLog` 逐行讀取。
- **執行詳情的記憶體標記**：每趟開始與結束各記一次記憶體（`RunDetailDto.memoryStart`／`memoryEnd`，`RunMemoryMarkDto`：`at`、工作集、工作集峰值、.NET 堆、GC 已提交、LOH、硬上限、SQLite 峰值、NLog 規則數，單位 bytes，可為 null；舊紀錄為 null），同時寫一行「里程碑」診斷；開始標記寫入時立刻落地一列，行程中途被殺、站台重啟補成「異常中斷」的那趟仍有開始標記、沒有結束標記。工作集峰值與 SQLite 峰值是行程啟動以來的累計值。因記憶體不足中止的趟，失敗原因（排程狀態卡、`ai-status`）與執行詳情的 Fatal／Error 診斷行都帶固定字樣「記憶體上限」（`RunFailureReasons.MemoryLimit`，內層或彙總例外裡的 `OutOfMemoryException` 也算）。執行詳情在時間軸之後、「PRTG 逐日」之前顯示一行「記憶體」摘要（開始：工作集、.NET 堆；結束：工作集、.NET 堆、峰值、SQLite 峰值；MB 整數，null 項目省略，只有一邊有值就只顯示那一邊）。
- **診斷資料匯出**（`GET /api/runs/export?days=N`，工具列「匯出分析資料」）：給 AI 分析用的單一 JSON，只有一種格式。
  - **權限與資源**：類別層 `DevMonitor|Maintain` 加 `[RequireViewAll]`，serverAdmin 回 403。單一併發（搶不到回 503 `capture_busy`）；檔案上限 16 MiB，超過回 413 `capacity_exceeded`，不截斷。寫稽核 `run_diagnostics_export`，只記天數、組數、趟數、位元組數與代號數，不記內容。沒有設定鍵，上限是 `RunExportLimits` 常數。
  - **內容**：`meta`（期間、省略項目 `omitted`、去識別化摘要）、`guide`（給 AI 的名詞解釋）、`context`（排程與模組設定白名單）、`dailyHealth`（每個資料日的狀態台數，`date` 資料日、`runDate` 處理日，不含主機名單；只收處理日在匯出期間內的列——執行總表最舊那一列的處理日早於期間起日，它的趟在檔案其他區塊找不到；列數等於匯出天數，最後一列是今天（`isToday`），今天還沒有取數趟時少這一列；`meta.schemaVersion` 4）、`runStats`（依作業與觸發類別、階段耗時、版本）、`signalGroups`＋`stacks`、`slowSql`、`abnormalRuns`、`aiFormatAnomalies`、`runMemory`、`upgradeMechanisms`（升級期一次性機制每組一列：`completed`／`pending`／`undeterminable`／`no-flag` 與依據值，讀不到依據一律 `undeterminable`、沒有完成旗標的那組 `no-flag` 附版本標籤；`UpgradeMechanismRegistry`，對應 BACKLOG「升級期一次性機制與退場條件」）、`dashboardBodyTimings`（`DashboardService.BuildBody` 整體與 11 段的次數、平均、最大、最近一次毫秒數，整體另有最大那次的可見主機數與天數；行程內統計、重啟歸零，一次都沒有未命中時次數 0、耗時為 null）、`prtgValueGapFill`（與 PRTG 維護頁「數值缺口補抓」同一個組裝點 `PrtgValueGapFillStatusProvider`，docs/PRTG-SPEC.md §3d）、`siteContinuity`（行程啟動時刻、最近心跳、近 7 天停機時段與分鐘合計，與健康頁站台連續性卡同一份 blob）、`prtgSnapshotHours`（PRTG 數值快照近 24 個完整小時，與健康頁快照卡同一個讀取點 `PrtgSnapshotDiagnosticsService.ReadRecent`；每小時目標數、查詢與成功批數、跳過輪數、是否預期暫停、原因碼與次數，沒有紀錄的小時 `recorded` 為 false；PRTG 擷取未啟用時 `attached` 為 false，docs/PRTG-SPEC.md §3b）；這幾節沒有接上來源時 `attached` 為 false（`upgradeMechanisms` 為空陣列）。`meta.memory` 帶匯出當下的記憶體快照與 GC 生效設定（`isServerGc`、`gcConserveMemory`、`gcHeapHardLimitPercent`、`gen2Collections`，bytes）；`runMemory[]` 是期間內有記憶體標記的趟（`runId`、`jobType`、`startedAt`、`start`、`end`），由舊到新、最多 200 筆（超過取最新並記入 `omitted`）。
  - **訊號組**：Warn 以上的診斷行，加上 `Output` 中去空白後行首為 `⚠`／`✗` 的行（只影響匯出多寡，不影響任何判定；分析結果類輸出排除）。先遮罩、再以 `RunMessageNormalizer` 正規化，組鍵含 logger，所以組數可能少於畫面；`source=log` 的 Error＋Fatal 次數總和必須等於同期異常彙總的次數總和。`stages` 依每行的時間與路線推回階段：本機、NetIQ、PRTG 三路的起點各以 `RunLogCapture.PushRoute` 標上路線（`local`／`netiq`／`prtg`），寫進該行紀錄的 `Route`，有路線的行只在該路的階段裡找；開始前、結束後、數值補抓、派工與體檢的行不帶路線。舊紀錄沒有路線，只有它們才會列出多個階段：同時落在兩個以上頂層階段時分不出是哪一個寫的，依 `RunTimingPhases.TopLevelKeys` 的固定順序以 `+` 相接全部列出（如 `netiq+prtg`），判讀時看同一組的 logger。
  - **不匯出**：正常趟次逐筆、一般輸出與里程碑、帳號與主機名單、訊號組內的 AI 回覆片段、prompt 全文。
  - **去識別化**（`RunExportDeidentifier`，一律套用，無開關）：順序固定為密鑰 → URL → 已知字典（長字串優先）→ 樣式。代號依首次出現配發、只在單一檔案內穩定、不用雜湊，檔案內沒有對照表；主機 IP 對應到同一個主機代號。字典來源讀取失敗，或序列化後掃描仍有字典原值、IPv4、Email、密鑰，一律中止並回 500 `export_deidentification_failed`，不給檔案。憑證用目前金鑰解不開（搬站或換金鑰後的舊值）不中止：略過實際值比對，改靠 `password=`、`passhash=`、`Bearer` 等樣式遮罩，名稱寫進 `meta.deidentification.undecryptableSecrets`；已不是目前認證方式的舊密文解不開時，名稱改寫進 `retiredUndecryptableSecrets`（目前沒有使用，不代表要重新設定，空也輸出空陣列）。`guide` 不進掃描；封閉集合的值整串放行；只掃值不掃欄位名（匯出沒有動態欄位名），避免帳號 `status` 這類常見詞讓匯出永遠失敗。標籤後的值只取單一詞，含空白的人名若不在字典內，後半可能漏遮；檔案 `meta` 寫明自由文字無法保證完全遮除。
  - **AI 回覆格式異常**（`aiFormatAnomalies`）：案例由降級欄位判定（`IAnalysisRecordQuery.QueryAiDegradedCases`，不比對標題）：`ai_degraded_attempts > 0` 且（仍待補，或已達 3 次上限），或存量資料中標題精確等於 `LogAnalysisService.AiFormatAnomalyHeadline` 的舊紀錄；涵蓋解析失敗與內容檢查失敗兩種。降級過但之後 AI 摘要補成功的主機日不是案例，也不會被選為對照組。每案帶 `degradedAttempts`（AI 排程對這個主機日降級的次數，舊標題資料為 0）與 `abandoned`；`attempts` 仍是摘要前綴寫的單次呼叫內嘗試次數，摘要解析不出前綴時 `attempts`、`reply`、`replyShape` 為 null。每案附遮罩後的回覆前 600 字、回覆類別、輸入特徵（`AiInputFeatures`）、同主機前後 7 天最接近、從未降級過的正常日作對照；最新 50 案另附遮罩後的問題清單。
  - **失敗診斷**：`ChatJsonAsync` 最終失敗且有內容層失敗時，以 logger `AiJsonDiagnostics` 寫一行 Warn（精簡 JSON：`finish_reason`、字數與 token 數、解析錯誤位置、各欄長度、回覆頭尾；另有 `emptyShape`——`category=empty` 時回覆只有 `[]` 或 `{}` 記 `array`／`object`；`rawChars`／`rawHead`／`rawTail`——清洗前（去 channel 標記與簡轉繁之前）原文的字數與頭 1,500／尾 500 字，與清洗後完全相同時省略；`reasoningChars`——伺服器另放在 `reasoning_content`／`reasoning` 的思考字數，只記長度）。回覆頭尾與原文頭尾走文字遮罩，孤立代理字元先換成 U+FFFD。`guide` 另寫明兩種「AI 失敗率」的分母（見下方「AI 格式異常降級」）。它不計入 `WarnCount`，執行詳情與異常彙總都不顯示，只給匯出。互動 AI 卡片不在 recorder 範圍內，不納入。
- **AI 跟隨取數**：AI 分析**沒有獨立的啟用開關**，AI 服務設定好（`IWebAiService.Available`）就一律啟用。
  取數執行一發佈當日 PRTG finding（`prtg-findings-ready`），`SchedulerRunState` 就發出通知讓
  AI 立刻開跑，**不等自己的 60 秒輪詢**——否則使用者按下「立即執行」後看到的是取數在跑、AI 卻閒著。
  即時觸發**不受 AI 執行窗口限制**（跟隨取數是「取數跑到哪、判讀跟到哪」）；
  取數執行中（finding 已就緒）與取數結束後 10 分鐘內，背景輪詢也視同跟隨取數、不看窗口；取數結束時另主動喚醒一次。
  窗口只管背景消化積壓，狀態卡那一列因此標示為「背景補跑窗口」，已在窗口內時顯示「窗口內，隨時可跑」。
  **未設定窗口**：排程狀態與 AI 狀態回 `aiWindowConfigured`（`ScheduleCalculator.HasAnyWindow`；後端在「窗口內」與「沒有任何窗口」兩種情況都把下一次時間回成 null，要看這個旗標才分得出來），
  閒置原因 `no-window`（唯一判定在 `BlockingIdleReason`）。畫面那一列有四種狀態各一句：AI 服務未設定／「—」（還不知道）／「未設定」加連到窗口設定的「前往設定窗口」／有窗口（下一次時間，窗口內為「窗口內，隨時可跑」）；
  後果與做法只寫在閒置說明：「未設定窗口，AI 不會自動執行；請到『AI 分析』設定背景補跑窗口，或按『立即補跑 AI』」。沒有 `Maintain` 的人窗口列只寫「未設定」、不給連結，閒置說明改寫「請管理員…」也不提「立即補跑 AI」（`disabled`、`backoff` 兩種閒置說明同樣處理）。沒帶旗標的舊回應照「有窗口」處理，不誤報。
- **AI 互動入口冷卻**：AI 網路層失敗（連線失敗、逾時、5xx、408、429）後，互動與對話車道在 `IAiRequestGate` 進入 60 秒冷卻（`AiRequestGate.NetworkFailureCooldown`，程式常數）：今日焦點、查詢歸納、判讀、整理說明、規則草擬、詢問 AI 不送請求、直接以失敗處理（今日焦點不出現、整理說明顯示一般失敗文字；「AI 暫時無法連線，請稍後再試。」是服務層的 `AiRequestGate.CooldownMessage`，只有 `api/ai/questions` 的回應會帶給使用者）；
  排隊中的請求在別人失敗後也走冷卻，不各等一次逾時；背景排程（自己有重試）不受影響；成功即解除（含設定頁／精靈的明確探測成功：`AiProbeService.ProbeNowAsync` 對全站閘道回報成功；背景探測成功不解除，探測失敗不開冷卻）；使用者取消（OCE 且 ct 已取消）不算失敗。冷卻狀態在全站閘道，不另 new 服務。
- **執行總表每日結論與補跑**（F21-2、F21-3）：每個資料日一句結論（`RunDayConclusion`，唯一產生點），欄位「結論」：取數進行中／「N 台失敗、N 台異常中斷、N 台未執行（今天那列寫尚未處理）」（失敗最多點名 3 台，全部可補跑時結尾「，可補跑」，只有一部分時「，其中 N 台可補跑」；今天那列的「尚未處理」不拿來比）／「N 台回空資料，待複查」／「全部成功」（有警告註明台數，含站台主機讀不到 Security 記錄檔的日子）／「這天沒有需要處理的主機」；
  十多欄計數收進展開（只列不為 0 的狀態，另有失敗主機完整名單）。失敗或未執行的列有「補跑這些主機」（`Maintain`，`data-maintain-only`；沒有可補跑的主機不出現）：把參數帶進既有的「立即執行」彈窗，預覽與確認流程不變——模式固定「只補跑失敗或未執行」、
  資料日換成回望天數（立即執行以回望天數涵蓋日子，沒有指定單一資料日的參數）、主機是後端算好的可補跑名單（只列目前會被查詢的 NetIQ 主機，與 run-preview 同一份 `HostListSelection`；按鈕台數與結論的「可補跑」照這份算；`scope=hosts`＋`hostNames`，`RunPreview`／`POST schedule/run` 都收；一次最多 `RunMonitorService.MaxRerunHostNames` 台，名單超過時退回全部主機；
  名單裡已不會被查詢的主機明說並要求重新整理，不靜默少幾台）。
- **四頁籤**：執行總表／
- **AI 待補順序**（`AiAnalysisHostedService.SelectNextBatch`，每批重算）：近日層（紀錄日 ≥ 今天−2）新→舊，跟著取數；
  其餘為積壓層，七日一塊、塊由新到舊、塊內同主機舊→新——舊日的 AI 結論先寫回，後一天 prompt 的【近期歷史】才看得到。
  近日層被完整性閘門擋住時直接取積壓層；查詢以 `PendingAiQuery`（日期範圍＋方向）在 SQL 端排序，不放大批次。
- **AI 格式異常降級**（`AiDegradation`；欄位見 DB-SPEC `ai_degraded_attempts`）：`ChatJsonAsync` 重試用盡仍有回覆原文但格式不合格時，主機日降級而非失敗。
  - **判定與重試**：空形狀（去空白後只剩括號，如 `[]`、`{}`）在內容層判為 `empty`；上一次類別為 `empty` 或 `no_json` 時，下一次請求關掉 `response_format` 文法、提示尾句改為允許先簡短思考再輸出一個 JSON 物件，其他類別（內容檢查沒過、截斷、型別不符）維持文法。**強制格式記憶**（`AiGrammarMemory`，全站閘道 `IAiRequestGate.GrammarMemory` 持有一份，鍵＝端點＋模型＋回覆型別）：同一鍵連續 3 次「帶文法的第一次嘗試回空（empty／no_json）」後，之後的呼叫第一次就不帶文法、提示尾端附允許先思考的尾句；停用期間每第 20 次呼叫帶文法探測一次，回非空即恢復；不帶文法的第一次仍是空回覆也恢復（不帶也沒用）；內容檢查沒過、截斷這類與文法無關的失敗不改變狀態。空字串的空回覆同樣計入；純傳輸層失敗不回報。數值為暫定常數，不是設定。診斷行在第一次因記憶而不帶文法時多一個 `grammarSkippedByMemory: true`。解析時有多個括號配對物件優先取最後一個通過內容檢查者。最終失敗寫 Warn（格式異常，主機日仍完成）；AI 服務不通（傳輸層失敗、主分析完全失敗）才是 Error。
  - **狀態**：降級的主機日 `AiAnalyzed=true`、`AiPending=true`、`ai_degraded_attempts` +1（同一交易內決定，`Math.Min(…, 3)`）；達 3 次改 `AiPending=false` 放棄、次數保持 3。一次嘗試＝AI 排程對該主機日的一次處理，同趟內 `ChatJsonAsync` 的重試不另計；同輪不會再選到同一個主機日（下一輪才輪到下一次）。成功的結果不改次數；沒有每日節流，背景輪詢下三次可能在短時間內用完（BACKLOG）。
  - **歸零**：任何「重標待補」都歸零——`MarkAllForAiRerun`（同一句 UPDATE）、PRTG 證據指紋變動重標、統計段 `Append` 重寫。歷史降級日不會自動補跑，要補用「強制重新分析」。
  - **AI 服務完全失敗**（沒有拿到任何回覆）不算降級：`AiAnalyzed=false`、`AiPending=true`、次數不變；標題同用規則層結論，後綴「（AI 服務未回應，AI 待補）」，沒有問題時寫「今日分析摘要暫缺」＋同一後綴。
  - **主機彙總的「最新狀況」**（儀表板排行、記錄頁主機檢視）：`HostRiskAggregate` 帶最新一天的 `LatestAiState`、`LatestAiDegradedAttempts`，前端 `latestStatusCell` 只在 `pending`／`retry`／`abandoned` 時加徽章，其他狀態維持純文字。欄位窄，`retry` 與 `abandoned` 用短徽章（`latestBadge`），完整說明在 `title`；儀表板的徽章自成一行，標題在下一行省略。
  - **標題與摘要**：標題由規則層結論加後綴組成——結論取命中規則的白話說明，沒有命中規則取最嚴重問題的來源與次數，沒有問題寫「今日偵測到 0 個問題」（上限 80 字）；後綴「（AI 摘要待補，第 N 次）」，放棄後「（AI 摘要已放棄：連續 3 次格式異常）」。摘要欄為「（AI 回覆經 N 次嘗試仍未通過 JSON 檢查，保留原文供參考）」加回覆原文。風險等級維持規則層判定。降級日仍是 `AiAnalyzed=true`，所以 `RiskReportService` 的分類 AI 深析與報告照常產生。
  - **排程趟次計數**：降級計入 `aiFailures`（`aiFailures = Failed + Degraded`），`aiCalls` 照舊含降級；降級算有進度，不觸發本批全滅防線；階段結果與趟次因此為「有警告」，階段說明寫「AI 回覆格式異常 N 筆」。
  - **兩種「AI 失敗率」**：呼叫層＝`AIService` 單次呼叫最終失敗次數／呼叫次數（診斷行、`signalGroups`）；主機日層＝AI 排程 `aiFailures／aiCalls`（趟次欄位、`runStats`），一個主機日算一次、降級算一次失敗。兩個分母不同，不能相除。
  - **AI 狀態代碼**：清單、詳情、主機彙總、儀表板主機排行、執行總表主機列都帶 `aiState`，由 `HostDayAiStatus.Of` 只看分析紀錄判定，由上往下先符合先用：`retry`（待補、詳情還在、格式異常次數大於 0）、`pending`（待補、詳情還在）、`abandoned`（次數達 3）、`done`（AI 已分析且資料庫原始標題不是空白；格式異常 1、2 次後詳情被保留期清掉的日子也落在這裡，紀錄上分不出後來有沒有補成）、`not-needed`（當天低風險）、`none`（其他）。
  - **前端**：狀態只讀 `aiState`，不比對標題、不由其他欄位推導。短詞、徽章字、說明是 `core/format.js` 的同一張表（`aiStateText`／`aiStateOf`），`retry` 的「第 N 次」取 `aiDegradedAttempts`。`AI_DEGRADED_MAX_ATTEMPTS` 與後端 `AiDegradation.MaxAttempts` 同為 3，`AiStateUiTests` 比對。
  - **徽章字與位置**（`aiStateBadge`）：

    | `aiState` | 徽章字 | 問題查詢清單 | 風險日詳情 | 主機彙總與儀表板的「最新狀況」 |
    |---|---|---|---|---|
    | `done` | AI（清單）、AI 摘要（詳情） | 放 | 放 | 不放 |
    | `pending` | AI 待補 | 放 | 放 | 放 |
    | `retry` | AI 待補（第 N 次格式異常） | 放 | 放 | 放，寫「AI 待補」 |
    | `abandoned` | AI 已放棄（格式異常） | 放 | 放 | 放，寫「AI 已放棄」 |
    | `not-needed` | 低風險，不需 AI | 不放 | 放 | 不放 |
    | `none` | 沒有 AI 摘要 | 不放 | 放 | 不放 |

    風險日詳情在 `abandoned` 時另常駐一行「想再試一次，請管理員到「排程作業」重新分析。」；案件授與檢視不顯示 AI 狀態。
  - **CSV**（問題查詢「複製為 CSV」）：明細最後一欄「AI 狀態」、主機彙總最後一欄「最新 AI 狀態」，內容是短詞。
  成功寫回的主機日從本輪 `attempted` 集合移除，失敗者保留到下一輪。完整性閘門（PRTG 證據指紋、事後追加 finding 重標待補、隔晚重判）見 docs/PRTG-SPEC.md §3。
- **AI 呼叫節流**：全站單一 `IAiRequestGate`（Core `AiRequestGate`，DI 單例）——互動車道（`WebAiService` 的小卡片與長文兩個實例）
  與對話車道（詢問 AI 的佇列）合計同時 2 條、共用冷卻，只有最長等待不同：互動 5 秒、對話 30 秒，逾時視同失敗走現行降級（實例自己的佇列與閘道各以該秒數為上限——閘道在佇列之後取，只限閘道等於沒限）。
  對話實例的佇列同時放行 2 題，其他實例一次一個；背景車道（取數執行內的週檢、AI 排程每個主機分片各一個實例、工作流恢復；取數路徑的深析關閉）
  上限＝`AiConcurrency`（每次取許可時重讀）；互動或對話在途時背景最多讓 30 秒。閘道在各實例自己的佇列之後取、`finally` 歸還，取消穿透。
  AI 排程一輪開始時解析一次 AI 設定，每個主機分片各建一個 `AIService`（逐實例佇列不跨分片共用，跨分片的併發上限由閘道負責），分片結束即釋放；輪中改設定下一輪才生效。
  例外：設定頁「測試連線」的 `AiProbeService` 以自己的 `HttpClient` 送一次 `max_tokens=1` 的請求，不經閘道（單次、使用者手動觸發）。
  閘道參數在 `AIService`、`AnalysisOrchestrator`、`AiAnalysisHostedService`、`HostDayWorkflowRecoveryHostedService`、`WebAiService` 皆為必填（傳 null 擲例外）；
  `AiRequestGateTests` 以正式 DI 解析三個 AI 消費端、斷言拿到的是全站閘道，並以反射守住各建構式的閘道參數非 nullable、無預設值。
  只有測試明確傳 `NullAiRequestGate.Instance` 取得不節流行為。
- **詢問 AI 的佇列**（`AiQuestionQueue`，singleton；端點 `AiQuestionsController`）：送出後立刻拿到編號，伺服器排隊、呼叫 AI、保管結果，前端以編號查進度。任何登入者可用，能問到什麼由備料以本人權限決定。
  - 端點：`POST api/ai/questions`（`AskAiRequest`）、`GET api/ai/questions/{id}`、`DELETE api/ai/questions/{id}`，前兩者回 `AiQuestionDto`（`queued`／`running`／`done`／`failed`，排隊時帶第幾位）。別人的、過期的、已取消的、不存在的編號一律同一個 404。送出與取消不推進資料版本；查進度以背景請求送出，不延長閒置時限（§6.1）。
  - 送出順序：AI 已設定 → 不在冷卻中 → 對話規則（`AiConversationRules`：10 輪、使用者 500 字、AI 1,500 字、角色交錯、最後一則是使用者）與有對應的備料 → 占名額 → 每人節流（`ManualAiThrottle`）→ 備料 → 排入。前面擋下就不做後面的事；備料失敗歸還名額，但每人節流的那一次照算（備料要讀資料，節流排在它前面）。對話陣列裡有空項目屬於輸入錯誤。
    編號由前端產生：送出後立刻換頁，新頁拿同一個編號接著查。所以送出的連線中斷不影響備料，只有這一題被取消才停下。
  - 名額：同時執行 2 題、等待 4 題（備料中的也占名額）、每人同時一題，先送入佇列的先執行。45 秒沒查進度視為離開，取消並讓出名額；取消會中斷到 AI 的連線。結果保留 5 分鐘、最多 200 筆，站台重啟即清空。期限以一次性計時器處理，沒有題目時不計時。
  - 失敗：給固定說明，原文只進記錄檔。執行中的一題使 AI 進入冷卻時，排隊中的全部立即以冷卻訊息結束。
  - 備料（`IAiQuestionBriefer`，scoped）依 `mode` 與 `page` 對應，在送出的請求內執行，交出組好的提示與「文字→回答」的轉換（`AiBrief`）；佇列不知道問的是什麼。各頁的備料見 §9.12。
  - `WebAiService` 有三個 `AIService` 實例：小卡片（8 秒／256 tokens）、長文（60 秒／768，整理說明與不經佇列的單次對話）、對話（60 秒／768，佇列專用）；都不重試。回覆碰到長度上限時 `AiAnswerDto.Truncated` 為真。
- **閒置原因**：AI 排程每輪輪詢有多個前置條件，任一不成立就整輪不跑，而狀態卡只顯示
  「閒置＋N 件待補」，使用者無從分辨是設定沒開、不在窗口、還是真的沒事做。
  `GET ai-status` 因此帶 `idleReason`（執行中為 null；字面值見 `AiIdleReasons`：
  `disabled`＝AI 服務未設定／`backfill-pending`／`outside-window`／`no-pending`／`waiting-fetch`／`backoff`＝無進度退避），
  判定只有一份：`AiAnalysisHostedService.BlockingIdleReason`，輪詢、跟隨取數的即時觸發（不看窗口）與 `GET ai-status`（`CurrentIdleReason`，**讀取時即時判定**，不用上一輪輪詢留下的值）共用；AI 卡的「AI 服務未設定」判斷跟著 `idleReason` 走；
  `waiting-fetch` 只在其他條件都成立時才報。取數正在等 PRTG 結果（`SchedulerRunState.IsWaitingForFindings`）時，輪詢開跑前先以 `SelectNextBatch` 試選一批，選不到就不開跑、記 `waiting-fetch`，不建執行紀錄也不進退避——待補全被完整性閘門擋住時，開了也是 0 件的空趟；有更早的待補照樣開跑，只處理那些。
  這道檢查只掛在輪詢：即時觸發（finding 就緒、取數結束）發出時都已不在等待中，手動觸發不經此檢查。閒置時 `progressPhase` 為 null。
  `backoff`：自動觸發（排程、跟隨取數）的一輪沒有任何進度（完成加降級為 0，停止的一輪不算）就暫停自動重試，
  間隔依連續次數 5→10→15 分（上限 15 分），跟隨取數期間上限 5 分；判定排在窗口檢查之後、待補件數查詢之前，退避中不查待補。
  儲存排程設定或系統設定、取數完成（`OnFetchFollowUp`）、任一輪有進度即解除；手動觸發（立即補跑、強制重新分析）不經此判定、不受退避影響，
  手動那一輪有進度也會解除。狀態存在 `AiAnalysisRunState`（行程內，站台重啟歸零）。
  `GET ai-status` 在 `idleReason == "backoff"` 時帶 `nextRetryAt`（套用跟隨取數上限後的實際重試時間），其餘為 null；前端提示「暫停自動重試中」並補「，約 HH:mm 再試」，只在仍有待補件數時顯示（待補 0 件沒有東西可補跑）。
  待補 0 件且原因為 `disabled`／`backfill-pending` 時，待補列寫「0 件（AI 服務未設定）」／「0 件（資料校正中，稍後再看）」而非「已全部完成」，提示列照顯示。
  前端有文案對照表，**查無對應時不顯示提示、絕不把裸值印給使用者**；
  `disabled`＝AI 服務未設定，閒置說明列出該原因並指路到設定頁、不帶件數（「背景補跑窗口」列同時顯示「AI 服務未設定」），
  `no-pending` 不需要說明（待補為 0 本身就講完了）。
- **待補件數快取 30 秒**：該查詢在實機要 7~15 秒，而狀態卡執行中每 3 秒輪詢一次
  ——不快取等於自己把資料庫打慢。AI 排程每輪收尾與整批重標時使快取失效。
  AI 排程的閒置輪詢與狀態 API 共用這份快取；跟隨取數期間（取數執行中與結束後 10 分鐘）與取數的即時觸發先使快取失效再實查，
  取數剛寫入的待補才不會被取數前留下的「0 件」擋住。處理迴圈只在每輪開頭實查一次，之後以「本批前總數－本批完成數」估算，
  只有整批全部失敗時才實查確認是否結束本輪。
  **查詢刻意在鎖外執行**：那把鎖同時保護 AI 排程的開始與結束，
  在鎖內查會讓畫面輪詢卡住排程狀態機十幾秒。
- **頁名與權限**：側欄名稱為「排程作業」；權限為 **DevMonitor 或 Maintain 任一**（OR 語意，
  `PermissionAttribute` 接受 `params Capability[]`）——serverAdmin 只有 Maintain 也要能進排程設定所在頁面。dev 進得來但只能看；排程設定／立即執行／停止等會動到系統的操作
  僅 `Maintain`（前端以 `data-maintain-only` 整批隱藏，後端各 API 逐一標註）。
- **設定讀到之後才顯示表單**：「排程設定」頁籤先顯示載入動畫，設定讀到並填好之後才顯示表單；讀取失敗顯示「載入失敗」與「重試」。
  空白表單看起來像「全部關閉」，補上執行窗口再儲存就會把排程停用。
- **排程設定卡**：頁頂新增——
  Enabled 開關（預設關，升級後零行為變化）、執行窗口清單編輯（最多 4 組 Start→End，支援
  跨午夜，儲存時後端 `ScheduleCalculator.Validate` 強制驗證格式/重疊）、AI 診斷傾印開關
  （開啟時常駐警示徽章「持續佔用磁碟，驗證完請關閉」；排程與手動觸發統一在
  `SchedulerHostedService.TriggerRunAsync` 以當下設定為準）、下次觸發時刻、目前執行狀態
  （觸發來源＋最新 milestone＋「停止」鈕）、「立即執行」modal（範圍全部主機／網段二選一、
  可選一次性回補天數、即時 run-preview 台數、≥50 台紅字加強警示、**「執行模式」下拉選單**
  （四選一，見 §10.9；預設值「只補跑失敗或未執行」推導出 `TriggerRunRequest.OnlyMissingOrFailed`：
  待跑判定是 `HostDayPostProcessor.NeedsBackfill` 這個唯一定義（缺日、或「AI 已設定且
  未分析且非待補且非低風險」——**`AiPending=true` 不算**：待補由獨立的 AI 分析排程消化，
  取數重抓它們只會與 AI 排程互相打架），呼叫端（缺漏日掃描、預覽）共用，不各寫一份。低風險日不跑 AI 是合法終局、AI 未設定時 `AiAnalyzed` 恆為
  false，兩者都不算失敗；AI 未設定時預覽回應帶 `AiDisabled`，畫面明講此選項僅補跑缺漏日。
  `SchedulerHostedService.ComposeEffectiveRequest` 逐欄重建 `RunRequest`，新增欄位必須同步加入；
  反射守衛測試斷言欄位全數傳遞）、
  **送出前的 PRTG 提示**：`PrtgEnabled` 為 false **且連線已設定**（位址＋依認證方式檢查 token／帳密／passhash
  的「已設定」旗標，與後端 `PrtgClientFactory.HasUsableCredentials` 同義）時，先跳確認框
  「PRTG 尚未啟用／仍要開始」。**連線根本沒設定的站台不提示**——每次手動執行都被問一次只會讓人麻痺，
  而「連線填好了卻忘了開擷取」才是真的會讓人白跑一晚的狀態。提示不分執行範圍：
  網段範圍的手動執行一樣會走 PRTG 日路徑（它只看設定不看範圍）。前端只是提前問，
  後端短路行為不變。PRTG 已啟用、範圍為全部主機且回望天數大於 1 時**再問一次**：激進策略提示「會對 N 天的觸發主機逐顆查詢歷史值、可能耗時數小時並明顯增加 PRTG 負載」並建議縮小天數或改保守；保守策略開「PRTG 回望範圍」確認框：說明會補齊 N 天的狀態變更與規則評估，並有預設勾選的「一併補齊這 N 天的 PRTG 逐小時數值」（`includePrtgValues`，後端在同一趟結束前接續回填，docs/PRTG-SPEC.md §5）——勾選框旁顯示 `GET api/admin/settings/prtg-estimate` 的估算（全部已對應主機 N 台、sensor M 顆、約 K 次查詢、至少 T 分鐘（取併發估算與 historicdata 配額下界較大者）；網段範圍只算該網段），估算回來前「仍要開始」停用並標「估算中…」，查詢達 2,000 次預設不勾，不能補（白名單為空、沒有 sensor）時停用勾選並說明。指定主機更新的 PRTG 只處理昨天，不問）、**「分析本機主機」開關**：停用後排程與立即執行
  都只跑 NetIQ（`RunRequest.IncludeLocal`，`SchedulerHostedService.TriggerRunAsync` 統一以當下
  設定覆寫，同 DebugDump 慣例）、「全部主機」範圍與 run-preview 不含本機、主機詳情頁對本機
  隱藏「指定主機更新」、指定本機主機更新回 400、執行總表本機空白日顯示「本機分析已停用」
  而非「未執行」（`RunMonitorService`＋`RunDaySummaryDto.LocalDisabledCount`）。出廠值是分析本機；設定從未存過（`updatedAt` 為空）且已有啟用中的 NetIQ 主機（`hasNetiqHosts`）時，
  有維護權限的人看到的表單預設不勾並說明原因，存檔才生效。**Linux 主機與 Windows 主機同樣取數**：
  Sentinel 搜尋依 `Os` 分流查詢與映射，兩者走同一條 `pollableIds.Contains(id)` 判斷，
  執行範圍、立即執行與 run-preview 的台數都含 Linux。窗口 End 到點時排程引擎
  對「排程觸發」的進行中執行發優雅停止（停在主機日邊界；手動觸發不受窗限不在此停）。
- **手動執行佔用排程窗口時說出來**：手動觸發不受窗口 End 停止（§1.4.4），一趟大回填可以吃掉
  整段窗口，而排程輪詢遇到 `IsRunning` 就直接略過；少了這個訊號，畫面上只看得到「排程設了卻沒跑」。
  狀態卡因此顯示一行說明（`status.skippedScheduleAt`），並在該次手動執行的最新訊息留一筆；
  **同一個窗口實例只記一次**（靠窗口起始時刻去重），否則每 60 秒輪詢就重複寫一則。
  文案要把補跑時機說準：手動執行結束時若仍在窗口內，`ShouldTriggerNow` 會判定該實例尚未觸發而
  **立刻補跑**；只有手動執行跨過窗口 End 才等到下一個窗口。
  **該窗口已經跑過就不算被佔用**（`ScheduleCalculator.WindowAlreadyTriggered`，
  與 `ShouldTriggerNow` 共用同一個判定）——22:00 觸發、22:40 跑完、23:00 有人按立即執行時，
  少了這道判定會報「22:00 的自動觸發被佔用」，但它明明跑完了。
  訊息進狀態卡與 NLog，**不進里程碑**：里程碑屬於某一次執行的紀錄，而這件事發生在輪詢執行緒、
  拿不到那次執行的 recorder；事後追查走 NLog。
- **三軌進度收成單一型別**：`SchedulerRunState` 的三組 `(Phase, Done, Total, Completed)` 是一個
  值型別 ×3，開始與結束共用同一個 `ResetTracks()`——逐欄重設會讓兩處各有一份 12 欄的清單、
  必須手動保持同步，漏一個就是上一趟的進度殘留在畫面上。**status API 的欄位名與這個內部結構無關**。
- **AI 進度只推分子**：AI 排程按主機分片並行，回報寫成「讀分母再寫回」是 read-modify-write，
  兩條分片會互相蓋；改用只推進分子的方法，且**分子只增不減**（分片完成順序不定，
  晚到的舊值不得把進度往回拉）。
- **手動觸發即回**：`POST run` 只等到「確定開始」（取得跨行程 Mutex）就返回，分析在背景
  繼續、進度由 status 輪詢——不能等整趟跑完，HTTP 請求會被掛住數小時。
- **開始時間／已耗時**：狀態卡依狀態 API 的 `startedAt` 顯示開始時間與已耗時。前端每秒
  本地計時，輪詢回來時用 `startedAt` 重設校正飄移（分頁背景、系統睡眠都可能讓
  `setInterval` 累積誤差）。
- **執行進度條**：狀態卡在執行中顯示**三條**進度軌——
  「本機分析／NetIQ 機房分析　x / y 主機日」與「PRTG 結構同步 x / y 台／數值取數 x / y sensor」
  （PRTG 那條的標籤依當下 phase 變動）；前兩條粒度為主機日，
  經 Core 的 `IRunProgress`
  介面回報（本機段逐日、NetIQ 段各 Sentinel 平行掃描完 plans 後累加分母、逐主機日累加分子
  ——分母隨掃描逐步變大、只增不減），Web 端 `WebRunProgress` 落地 `SchedulerRunState`，
  status API 帶 `progressPhase/progressDone/progressTotal`。total=0（清理／掃描階段）顯示
  不定進度動畫。`NetiqPipelineService` 的進度輸出走 `IRunConsole`（不是 `Console.WriteLine`：
  站台沒有主控台接收端，寫到主控台的話排程跑到 NetIQ 段（整晚大宗）時狀態卡訊息會凍結）。
  **輪詢自我調速**：執行中 3 秒、閒置 10 秒；偵測 `isRunning` true→false 時
  自動刷新執行總表＋toast「執行已結束」，使用者不必手動重新整理。
  **PRTG 進度軌**：PRTG 擷取與本機／NetIQ 並行，因此在 NetIQ、本機之外自成一組**互不覆蓋**的欄位
  （`prtgProgressPhase/Done/Total`）。phase 為 `prtg-wait-sync`（等手動作業——同步或回填——結束，PRTG-SPEC §5a）／
  `prtg-sync`（結構同步的總稱，實際回報走三個 `prtg-sync-*` 子階段）／
  `prtg-values`（每日數值）／`prtg-triggered`（觸發式取數）／`prtg-done`（放在 finally，
  成功失敗都送，**帶取數主機數與目標 sensor 數；若目標 sensor 為 0，會保留前一階段的進度數字並標記完成**）。完成畫面不可把保留下來的結構同步台數當成已取值 sensor 數；保守策略應說明數值由快照累積，實際數值筆數指向執行詳情。
  **`ReportProgress` 的最後一個分支是 catch-all（寫進 NetIQ 主組）**——PRTG 的 phase
  必須顯式分支，否則會蓋掉 NetIQ 的進度條（已有反例測試釘住）。
  **PRTG 歷史回填**另有自己的進度（獨立狀態物件與端點，不走 `SchedulerRunState`）：
  先是「讀取狀態變更：N / T 台」（整趟只查一次，逐裝置查詢；總台數還不知道時只印已完成台數），之後「第 X / N 天（日期）：sensor a / b」，換日時 sensor 進度重設；
  結束後被停止的顯示「■ 已停止」。
  進度欄位加在 `PrtgBackfillRunState` 自己身上，**不動它繼承的 `PrtgProbeRunState`**
  ——環境探測沒有自然分母，刻意不加進度。
  **AI 補寫進度**：取數執行不含 AI（見 docs/DETECTION-SPEC.md「取數排程與 AI 服務」），補寫的進度在排程作業頁的
  「AI 分析狀態」卡（`/api/admin/schedule/ai-status`：執行狀態、已處理／目標件數、
  **待補積壓總數**、最後訊息），執行歷程以 `JobType=ai` 的 BatchRun 進執行紀錄逐筆視角。
  只有一行可顯示的讀取端（`/api/run-activity` 執行中告示、健康診斷 `AnalysisPhase`）：
  取數側由 `SchedulerRunState.LatestActivity()` 單點決定（netiq 主進度優先、本機次之、PRTG 最後）；
  `/api/run-activity` 在取數閒置時輪到 AI 排程（單位「件」）——優先序 取數 > AI。
  **本機／NetIQ 並行執行**：`AnalysisOrchestrator` 以 `Task.WhenAll` 並行本機與 NetIQ——2000 台規模下本機回補多天時，NetIQ 不必
  空等本機，兩者寫入不同主機、不同資料列。本機路徑的 `IRunConsole` 輸出全部加
  `[本機] ` 前綴（NetIQ 既有的逐 Sentinel 前綴不變），並行後交錯的輸出才分得清誰是誰。本機
  與 NetIQ 各自一條進度軌、互不覆蓋（結構見上方「三軌進度收成單一型別」；並行後兩路同時回報，
  共用一組欄位會出現「進度卡住不動」）；status API 各帶一組欄位，狀態卡畫出對應的進度條
  （只在有值時顯示，不像 NetIQ 主進度條「執行中就無條件顯示準備中」——`NetiqHosts` 範圍時
  本機不執行，`LocalOnly`／無 NetIQ 主機時 NetIQ 也不該顯示一條假的準備中，兩條軌都是
  「有回報過才顯示」）。失敗語意維持嚴格：任一路未攔截的例外仍讓整趟判定失敗，`Task.WhenAll`
  保證回傳的 Task 要等兩個輸入 Task 都進入終態才完成，`runRecorder.Finish()`／`Dispose()`
  （單一匯合點呼叫，未加鎖）與 `IssueCaseCoordinator`（`RecordHandlingLog.LogId` 靠實例層級
  鎖擋撞號）因此不受影響——兩路共用同一個 `AnalysisRunContext` 執行個體是這裡安全的前提，
  不是巧合，未來異動不能讓任一路各自另建一份。連線池上限 `AnalysisMaxPoolSize` 再 +1，
  覆蓋本機迴圈現在會與 NetIQ 峰值並行度同時競爭連線的情境。
  **NetIQ 完工訊號**：NetIQ 可能比本機早跑完（主機少、本機在回補多天缺漏）。`RunNetiqAnalysisAsync` 收尾
  （`finally`，成功／失敗／取消皆會送）送 `RunPhases.NetiqDone`，`SchedulerRunState` 把這一軌標成完成、
  保留最後的數字：`LatestActivity()` 跳過已完成的軌，單一告示讀取端（`/api/run-activity`、健康診斷）
  接著顯示還在推進的本機，不會停在 NetIQ 跑完當下的舊值；狀態卡的 NetIQ 進度條顯示「已完成」。
  **Pipeline 警告上收**：NetIQ 各 Sentinel 掃描
  過程累積的警告（涵蓋範圍不完整、頻道疑慮等）執行完成後彙整成一則里程碑，取前 2 則＋
  「…（完整清單見執行詳情）」，不必到單次執行詳情逐條翻找。
- **四頁籤**：執行總表／
  異常彙總／執行紀錄／排程設定，沿用設定頁既有的 `nav-tabs`＋`bindTabs` 模式；天數篩選移到頁籤列
  下方（切到排程設定時整組隱藏），前三個報表頁籤共用同一次 API 抓回的資料（`load()` 一次 `Promise.all` 三支端點），切頁籤只是
  切換面板可見度，不重打 API。頁籤 `<ul>` 與面板必須是同一層手足元素（比照 `#settings-tabs`）：
  `bindTabs` 用 `tabsEl.parentElement` 找 `[data-panel]`，頁籤若被包進日期篩選的 flex 容器就找不到面板。
  - **執行總表**（**每個資料日一列彙總**：成功/**已回補**/有警告/失敗/**已停止**/異常中斷/執行中/
    未執行計數、空資料待複查計數＋失敗主機清單）＋單日主機明細（**點列就地展開**該資料日逐主機狀態，§2——懶載入 `onRowExpand`，`GET api/runs/day/{資料日}?page=&pageSize=&sort=&dir=&status=`，排序、狀態篩選與分頁在後端（`RunMonitorService.GetDayDetailPage`；排序鍵 hostName／status／workflowComplete／daysAnalyzed／errorCount，沒跑過的值排最前、降冪為整體反轉；`status` 只列該狀態、總數跟著篩選，展開區上方的「狀態」下拉選單帶入，換狀態回到第 1 頁），工作流各腿狀態只讀當頁主機，以「處理進度」排序時才讀全部；該日的風險與 AI 欄位一頁一次查詢。AI 步驟以 `aiState` 換算後（`HostDayAiStatus.ToLeg`，不寫回資料庫）再判定是否做完與是否需注意，查不到分析紀錄時由工作流反推。任一步有問題（分析、PRTG、案件失敗或部分失敗，AI 已放棄，郵件部分寄出或寄送失敗，恢復原因是內容無效、主機識別無效或內容過大）時 `workflowOutcome` 是 `partial` 或 `failed`。郵件狀態 `failed`＝有失敗而且一封都沒寄到。`workflowComplete` 排序鍵依 `workflowOutcome` 分三級：有問題、還沒做完、做完（沒有紀錄的排最前）。「有警告」的列一律帶 `statusNote` 說明原因；PRTG 腿不適用於該主機日（本機來源、詳情已清除）時顯示「不適用」，與全站未啟用 PRTG 的「未啟用」分開（PRTG-SPEC「PRTG 腿適用性」）；各列排序／篩選／分頁狀態獨立、可同時展開多天）。
    **主機表**三欄：「主機、狀態、處理進度」（992px 以下只留主機欄，狀態、原因、進度排在主機名下面）。「狀態」下面一行寫 `statusNote`。「處理進度」每一步都做完或不需要做寫「完成」（`aiState` 為 `none` 寫「完成（沒有 AI 摘要）」）；否則只列步驟，有問題的在前（橘點）、還沒做完的在後（藍點）。資料等待恢復：原因是內容無效、主機識別無效或內容過大寫「資料需檢查」，其他寫「資料排隊恢復中」；展開區附原因的中文（`core/format.js` `recoveryReasonText`，與健康頁共用），不認得的代碼不寫。`workflowOutcome` 是 `partial`／`failed` 而看不出哪一步寫「需注意」；`pending` 而看不出哪一步寫「待補」；沒有進度紀錄寫「—」。
    點一列展開每一步（「本機分析」或「NetIQ 分析」依 `isLocal`、PRTG、AI 摘要、案件、郵件）、升級前紀錄的「無階段資料（升級前紀錄）」、「檢視執行」與說明書連結（`/help/manual#scheduler/主機表的狀態與處理進度怎麼看`，另開分頁）；沒有進度紀錄也沒有執行可檢視的列不能展開。非本機主機的第一步跟著「狀態」（只改讀出的值）：狀態是失敗就寫「失敗」、整體算有問題；當天只有 PRTG 資料、工作流的成功是 PRTG 紀錄代填時寫「不適用」。AI 步驟的短詞在 `core/format.js` `aiStateText`，其他步驟的詞只在 `runs.js`，不認得的代碼寫「未知」。
    主機表與「執行紀錄」的「狀態」欄名有同一段 `?`（已回補、異常中斷、空資料待複查），「處理進度」欄名另有一段；全部狀態的定義在說明書。
    **列是資料日**（`Date`，表頭「資料日」）：主機狀態、PRTG 都是這一天的資料，之後任何一趟補跑都歸在同一列。
    **列哪些主機**：啟用中的登記主機，加上有執行紀錄的站台機器名；停用或已併入別台的主機只在當天真的跑過本機分析時才算入。
    **加入前的日子不列**：資料日早於主機加入日（主機清單的建立日期），而且那天沒有任何分析紀錄（只有 PRTG 紀錄不算）、取數回執或執行紀錄的主機，不列入台數、「未執行」、單日明細，也不在「補跑這些主機」裡；有任何一種紀錄的日子照算（含事後回補），回執讀不到時照算。沒有加入日的主機與只出現在執行紀錄的名稱照算；停用後又啟用的期間沒有歷史可查，仍算「未執行」。
    排程處理日是資料日的隔天（`RunDate`），「執行日與時間」欄以它開頭；`RunMonitorService` 內部仍以處理日 D 計算（NetIQ／本機核對 D-1），輸出時標成資料日，換算只在 `GetDaySummaries` 與 `GetDayDetailPage`。
    **今天處理的那一列**：今天已有取數趟時，第 1 頁多一列（資料日＝昨天，`IsToday`，執行中再帶 `InProgress`），日期旁標「今日處理」（執行中為「今日處理・執行中」），不佔 `days`、`TotalDays` 不含它；今天還沒處理到的主機是「尚未處理」，不是漏跑。今天沒有趟就不出現。
    **空資料待複查**：NetIQ 帳本最新狀態為 `EmptyOnce` 的主機日，主機狀態值是 `recheck`（畫面「空資料待複查」），
    計入 `RecheckCount`、不計入 `NotRunCount`，在獨立的「空資料待複查」欄（緊接「未執行」，表頭說明寫明它不是漏跑）。「未執行」格只放未執行數（數字用次要文字色）：今天的列寫「N（尚未處理）」、其他日期只寫 N。
    「空資料待複查」格寫台數；「還在進行的那一天」的列在數字下方寫何時再查（`RecheckNote`，由 `RunMonitorService.RecheckTiming` 產生：「約 HH:mm 複查」／「下一窗口複查」／「排程未啟用，不會自動複查」），過去的列只寫台數。主機明細說明與續跑規則同一判定：
    自動重查還沒用完（`NetiqAttemptStatus.AutoRetryExhausted` 為 false）時依 `RunMonitorService.EmptyRecheckNote`（「空資料，」＋`RecheckTiming`）寫三種之一——排程未啟用「空資料，排程未啟用，不會自動複查」、
    今天的格子且窗口內排得進「空資料，約 HH:mm 複查」（時刻只由 `ScheduleCalculator.NextEmptyRecheckAt` 算）、其餘「空資料，下一窗口複查」。「還在進行的那一天」由 `ScheduleCalculator.LiveRunDay` 判定（跨午夜窗口過了午夜仍是開跑日那一列）。空資料待複查不受自動重查上限限制，不會出現已用完文字。
    **今日列「最後一趟結束時尚有」**（`PendingSummary`，只在 `IsToday`）：今天還有尚未結束且未判定異常中斷的取數趟時不顯示；否則取今天開跑、已結束或已判定異常中斷的最後一趟取數趟；
    異常中斷寫「最後一趟異常中斷」，否則 `RunResume.HasWork` 時寫「最後一趟結束時尚有：」＋`Describe()`；顯示在「執行時間」格第二行之後。
    過去日期不顯示（那是當時的快照）。今天執行中且第一行原本會是「—」時，改寫「進行中」（有異常中斷或 AI 補跑文字時保留原文字）。
    **列數錨點**：`days` 代表列數，處理日範圍 `[Today-days, Today-1]`（資料日 `[Today-days-1, Today-2]`），分頁數學不變；
    昨天的資料由今天處理，只以上述附加列出現。今天的執行另看狀態卡與「執行紀錄」頁籤
    ——**異常彙總與執行紀錄刻意仍含今天**，它們是事件清單、不是主機×日視角。
    「執行日與時間」欄是處理日當天開跑的趟（跨午夜仍以 `StartedAt.Date` 歸日），第一行以處理日 MM-DD 開頭：
    第一行是取數趟與跟隨取數 AI 趟（`Trigger=fetch-followup`）的最早開始～最晚結束與總耗時（聯集，重疊不重複算）；
    同日多趟時第一行加「共 N 趟」（起訖差會大於總耗時）。第二行小字「本機 2 秒 · NetIQ 44 秒 · PRTG 30 分 · AI 1 分 27 秒」（`Branches`，舊趟沒有階段資料時寫「無階段資料（升級前紀錄）」），PRTG 是 `prtg`、`prtg-sync`、`prtg-triggered`、`prtg-value-fill` 的聯集，展開列再列子階段（`SubPhases`）；當天另有非跟隨的 AI 趟（排程補跑、手動）時加「另有 AI 補跑 N 趟（M）」
    （`OtherAiRuns`、`OtherAiSeconds`），這些趟不進第一行的起訖與總計；當天只有這類 AI 趟時第一行就寫「AI 補跑 N 趟（M）」。
    **補跑行**：這個資料日的 NetIQ 主機日回執或 PRTG 逐日統計指向處理日以外開跑的趟時，多一行「另於 MM-DD HH:mm 補跑」（`CatchUpStartedAt` 新到舊最多兩趟，其餘「等 N 趟」＝`CatchUpMore`）；
    趟屬於哪一天以所屬排程窗口的開始日為準（`BatchRun.WindowInstanceStart`，沒有才用開跑日），跨午夜窗口過了午夜的續跑與空資料複查不算補跑；
    補跑趟的耗時不併入這一列（一趟補跑同時處理多個資料日），本機分析沒有「哪一趟處理了哪天」的紀錄，不列；回執指向的趟已不在讀取範圍時略過。
    `dailyHealth.date`（診斷匯出）是資料日、`runDate` 是處理日，只收處理日在匯出期間內的列；`recheckCount`／`pendingSummary` 同上；`notRun` 不含空資料待複查。`dailyHealth.totalSeconds` 即第一行的總耗時，含跟隨取數 AI 趟，不含排程補跑與手動的 AI 趟、異常中斷的趟。
    展開列列本機／NetIQ／PRTG／AI 各路區間與耗時，最後一列「總計」（`RunDayTimingBuilder`）；AI 路在趟沒有階段資料時用整趟起訖。
    異常中斷的趟不計入聯集（結束時刻是站台重啟時刻），只寫趟數與最後活動；
    當天已完成的取數趟全部沒有階段資料（升級前紀錄，`FetchRunsWithoutPhases` 等於 `FetchRuns`）時，本機／NetIQ／PRTG 顯示「無階段資料（升級前紀錄）」，新舊混合時只用有階段資料的趟計算；當天完全沒有趟次才是「—」。AI 趟不進主機×日。
  - **異常彙總**（Error/Fatal 按訊息聚合，可切換含 Warn，見本節「異常彙總的欄位」）。
  - **執行紀錄**：`GET api/runs/list?days=N`
    （`RunMonitorService.GetRunList`），點列就地展開階段時間軸（`core/run-timeline.js`：每個階段一條、依整趟比例定位，起訖、耗時、結果都有文字；PRTG 子階段縮排；異常中斷的耗時顯示「—」），逐筆列出每一次 `BatchRun`（不是按日期/主機彙總）—
    主機／**作業類型**（取數分析｜AI 分析，`BatchRun.JobType`）／狀態／開始時間／耗時／
    觸發來源／分析天數／警告與錯誤數，回答「這一次到底跑了多久、誰觸發的」，同一天內的
    多次手動重跑各自一列。AI 分析排程的每次執行也寫一筆（`JobType=ai`，AiCalls/AiFailures
    為該輪完成／失敗件數）；主機×日視角的執行總表**排除** `JobType=ai`（那不是
    「哪台主機哪天跑了沒」的語意，混入會把執行主機當成幽靈主機列進總表）。狀態判定（success/failed/stopped/
    running/stuck/warning）只在 `BatchRunStatus.Compute`，這裡與 `BuildCell`（總表逐主機明細）共用。「檢視執行」按鈕重用既有的
    執行詳情 modal。
  - 單次執行詳情（改 `showDetailModal`，統計＋逐條 log，等級篩選、exception 展開）。
- **本機主機的「已回補」狀態**（§3）：立即執行回補會把缺漏日的分析紀錄補到
  被補的那些日期，但 `BatchRun` 只登記在觸發當天——被回補日期若只看 `BatchRun` 會顯示「未執行」。
  `RunMonitorService` 對 local 主機在當日無 BatchRun 時 fallback 查「D-1 是否有分析紀錄」
  （與 NetIQ 同一套日期對應、同一次 `ListHostDates` 查詢），存在則標新狀態 `backfilled`
  （「已回補」淺綠）——刻意不冒充 success，「當天真的有跑」與「後來補的資料」要分得出來。
  未登記主機（HostId=0）不走 fallback（舊紀錄 HostId 也可能為 0，跨主機誤配比顯示未執行更糟）。
  立即執行 modal 的「回望天數」有效上限＝**目前的歷史資料保留天數**
  （`NetiqOptions.GetEffectiveBackfillDaysLimit`；超過保留期的回補下輪就被清掉，白跑），
  編譯期絕對天花板 `MaxBackfillDaysLimit`＝365 只供 DTO `[Range]` 用；超過有效上限回 400，不靜默 clamp。
  三處輸入框（排程作業／NetIQ 維護／主機詳情「立即更新」）的 max 與說明都由 API 帶回的
  `maxBackfillDays` 填入（共用 `ui.js` 的 `applyBackfillDaysLimit`）；與趨勢基線窗口
  `TrendWindowDays`＝14 脫鉤。文案講明：檢查最近 N 天內的日子——沒有分析紀錄的補跑、
  已有紀錄的依「執行模式」重新分析（模式為預設的「只補跑失敗或未執行」時不重跑任何既有日）；
  **本機主機與 NetIQ 主機都適用**，留空則沿用 NetIQ 維護頁設定（本機留空時回補趨勢窗口內的缺漏日）。
- **「已停止」狀態**（§1.4.4）：手動停止或窗口 End 的優雅停止回填
  `BatchRun.Stopped`（JSON 缺欄容忍，零遷移）＋里程碑「執行已優雅停止…」——是獨立狀態、
  不是失敗也不卡執行中；不列入失敗主機清單，剩餘缺漏日由下次執行自動回補。
- **觸發來源欄**：`BatchRun.Trigger`（`schedule`／`fetch-followup`（AI 跟隨取數）／`manual:{帳號}`／`console`；舊紀錄 null
  與 console 統一顯示「工作排程器」——升級前唯一的觸發來源，語意等價）。
- **矩陣為每日彙總**：「主機×日期」色格在兩千台 × 90 天下會有
  最多 18 萬格 DOM，因此每日一列（`RunDaySummaryDto`：各狀態計數＋失敗主機清單**上限 10 台＋「其他 N 台」**），
  點日期下鑽該天逐主機明細（`RunDayHostStatusDto`），再點主機看單次執行詳情。狀態判定在 `BuildCell`。
- **NetIQ 主機的執行狀態以分析紀錄判定**：NetIQ 主機沒有個別的
  `batch_runs` 紀錄（`NetiqPipelineService` 只以跑批次的那台機器名義登記彙總的一筆），
  逐台比對 `BatchRun.HostName` 永遠比不到。`RunMonitorService` 因此
  依 `WebHost.Source` 分流：`local` 主機走 `BuildCell`；`netiq` 主機查
  `IAnalysisRecordQuery.ListHostDates`（只投影 HostId／RecordDate 的輕量查詢），
  監控日 D 對應「D-1 是否有分析紀錄」（管線在晚上跑、回補的是昨天的缺漏日）。
  只能判斷 success／none 兩態——分析失敗時管線刻意不寫入紀錄，與「沒跑」在資料面等價，
  是誠實的合併不是遺漏。已知取捨：主機首次回補多天歷史時，過去日期的列會回溯顯示成功。
  單日明細（本地排序＋分頁）與異常彙總（本地排序）使用 §8.6-2/7 的共用機制。
- API：`GET api/runs/summary?days=&page=&pageSize=`（回應含 `items/totalDays/totalPages/page/
  pageSize/maxDays`；天數上限 `max(90, RunLogRetentionDays)`，`maxDays` 供前端「全部」鈕取值、
  不在前端寫死；分頁以最新一頁為第 1 頁、只計算當頁日期，errors/list 的天數上限同一套）、
  `GET api/runs/day/{date}`、`GET api/runs/{id}`、`GET api/runs/errors?days=`、`GET api/runs/list?days=`
  （DevMonitor 或 Maintain）；排程（`api/admin/schedule`）：`GET/PUT options`（含 AI 兩欄
  `aiWindows`/`aiConcurrency`——AI 沒有啟用開關，見 §9.10）、`GET status`／`GET ai-status`（讀端 DevMonitor 或
  Maintain；ai-status 含執行狀態、進度件數、**待補積壓總數**；status 另含 `prtgLastScheduledDay`，見 §9.9e）、
  `GET run-preview?scope=all|segment|host`、`POST run`、`POST cancel`、
  `POST ai-run`（body `{forceRerun}`，強制重新分析走「停止→取得 gate→整批重標→重新開始」）、
  `POST ai-cancel`（寫端僅 Maintain，皆寫稽核 `schedule_*`）。網段輸入語法與 NetIQ
  匯入精靈一致（`NormalizeSubnetPrefix` 共用同一份，比對用 `CidrMatcher`）。

### 9.11 `/audit` 稽核紀錄（`ViewAudit`）
- 篩選（期間／帳號／動作／結果，「只看被拒的存取」快速鈕）、清單（時間/帳號/summary/result）、
  展開 before/after 對照。時間欄支援表頭排序（`dir`，預設新到舊）＋每頁筆數下拉。
- **版面（設計系統 v3）**：「內容」欄的摘要是每列主體（`lf-text-title`），其下「詳細」是 `disclosure`（箭頭加文字）展開 before/after JSON；
  時間與來源 IP 用 `lf-text-data`，帳號用 `lf-text-meta`。篩選動作（「只看被拒的存取」「查詢」）在篩選列右側。
- **動作篩選分組與搜尋**（X1）：「動作」下拉依代碼前綴分組（身分與存取、處理與交辦、問題、規則與靜音、使用者、主機與群組、匯入與資料來源、排程與系統；沒命中前綴的新動作歸「其他」固定在最後，不會因對照表沒更新而消失），組內依名稱排序；
  上方有「搜尋動作」輸入框，名稱或代碼包含關鍵字即顯示，已勾選的選項搜尋時一律保留，整組都隱藏時連標題一起隱藏。分組只影響呈現，動作代碼與名稱仍由 `GET api/audit/actions` 提供。
- API：`GET api/audit?from=&to=&userId=&actions=&targetKind=&result=&dir=&page=&pageSize=`、
  `GET api/audit/actions`（動作代碼與中文名稱對照）
- **預設檢視**：進頁帶近 7 天的起訖日期，並勾選「隱藏登入成功與登出」（送 `excludeActions=login,logout`；登入失敗照常列出）。
  同時指定了動作時以指定的動作為準（不套用排除）。取消勾選就看得到登入與登出；「不限日期」一鍵清空起訖日期。
  網址帶任何條件（`from`、`to`、`userId`、`actions`、`result`、`excludeActions`）進來時兩項預設都不套用，完全照網址。排除條件與其他篩選條件同一路徑：總筆數與分頁以排除後為準，沒給起日時查近 90 天。
- **帳號條件**：可搜尋的單選下拉（預設「全部」，已停用的帳號仍可選並標示），送 `userId`。伺服器換成該帳號名稱比對，所以同一個帳號沒有使用者編號的紀錄（登入失敗）也列出。
- **條件寫在網址**：查詢後以 `history.replaceState` 寫回日期、帳號、動作、結果、排除登入、排序與頁碼，重新整理或分享網址得到同一組條件；「不限日期」寫成空的 `from`／`to`，與「沒帶條件」分得開。
- **找資料**：本頁套用一句話帶出的條件（§9.12）；沒有「問這頁」——只交得出目前這一頁的紀錄，AI 會把「這頁沒有」說成「沒有」。

### 9.12 詢問 AI 的浮動對話（全站）

右下角的圖示與面板，由 `core/layout.js` 在每頁裝一次；AI 未設定（`GET api/ai/status` 的 `available`）、登入頁、沒有頁面模組的頁、報表大螢幕模式與列印都沒有。送出與查進度的伺服器端規則見 §9.10「詢問 AI 的佇列」。

- **三個分頁**：「問這頁」（`page`，有登記的頁才有）、「問操作」（`manual`，每頁都有，§9.9c）、「找資料」（`find`，每頁都有；救援帳號沒有業務資料檢視，只在稽核紀錄頁有）。沒選過分頁時開第一個能問的；使用者換過就記住。不以 AI 或規則判斷使用者想問哪一種；回答下方有「改用問操作再問一次」。
- **模組分工**：`core/ai-assistant.js`（開合、分頁、流程）、`-store`（保留）、`-question`（送出與查進度）、`-messages`（呈現）、`-find`（找資料的結果）、`core/ai-prompts.js`（全站預設提問，依頁面、分頁與能力過濾；新增頁面或改用詞只改這一份）。
- **說明與提示字**：三個分頁在還沒問過時各有一句說明（問這頁看這一頁現在顯示的資料、問操作查說明書不看這一頁、找資料把一句話換成篩選條件），輸入框提示字依分頁各一句。例句只放在可以點的預設提問上。
- **輸入框**：和「送出」共用一個外框（DESIGN-SYSTEM §8.3）。一行起，隨內容長高到 8.5rem 且不超過畫面高度的四分之一，再多在框內捲動，送出後回到一行，換站台字級時重算高度。空白（只有空白字元也算）或等待回覆時「送出」停用。
- **放大**（寬度 992px 以上）：標題列「放大／縮小」。放大後靠右貼齊、上下滿高，寬 `max(26rem, min(48rem, 60vw))`，不加遮罩，左側頁面照常操作；圓形圖示藏起，改用標題列的關閉鈕收起，提示訊息移到左上。選擇跟對話存在一起（換頁保留、關分頁恢復）；視窗縮到 992px 以下顯示一般大小但不清掉選擇。三種情形自動縮回預設大小：點面板裡通往別頁的連結（按住 Ctrl／Cmd／Shift 開在新分頁或新視窗時不算）、「找資料」把條件帶進或還原到目前這一頁、鍵盤焦點走到被面板蓋住的地方。
- **標題列**：題數寫「已問 N／10 題」，寬度小於 768px 只寫「N／10」。
- **頁面登記**：`registerAiPage({ getQuery, askPage, experimental, intro, focus, applyQuery, getBlocked, onCoverChange })`（`intro` 是接在「問這頁」說明後面的一句），回 `{ refresh(), close(), coveredFrom() }`：條件或能不能問改變後呼叫 `refresh()`，放大的面板蓋住頁面自己的東西時用後兩者與 `onCoverChange` 處理。儀表板與報表在這段期間（報表看目前視角）的資料沒載入成功時以 `getBlocked` 擋下「問這頁」；頁面代號就是頁面模組的檔名，不必登記。前端只送「在哪一頁、當下的條件、問了什麼」，資料由伺服器依本人權限重取。
- **開合**：桌面是面板，開著仍可操作頁面；寬度小於 768px 是全螢幕，背景設 `inert`。Esc 收起並把焦點還給圖示；選字中的 Enter 不送出，Shift+Enter 換行。彈出視窗開啟時面板暫時收起，關閉後還原。提示訊息的容器避開圖示與面板（`layout.css` 的 `body:has(> .lf-ai)`）。
- **等待**：依序顯示「送出中」「排在第 N 位」「AI 回答中」與已等秒數，可取消；收起或換頁都接著等，回覆到了圖示出現提示點。失敗的題目留在原處附「重送」，文字放回輸入框；「問這頁」不能問時（`getBlocked`）「重送」停用。沒有題目在等時不發查進度的請求。
- **保留**（`sessionStorage`，不進資料庫）：鍵含使用者 Id 與站台版本，登入頁載入時整批清空，所以登出、逾時、換帳號都看不到前一人的內容；分頁開著跨過升級時從頭開始，因為上一版存的訊息新版不一定畫得出來。「問這頁」的一串綁頁面代號加條件的查詢字串（`page`、`pageSize` 不算條件），條件改變後舊的一串標「依先前的條件」且不能續問；「問操作」跨頁共用一串。最多 5 串，超過丟最久沒問的，「問操作」不丟。每串 10 輪，「清除重來」重新開始。
- **回答**一律經 `markdown-lite.js` 呈現（DOM 組裝、不用 `innerHTML`；LaTeX 換成一般文字，§9.9c）。碰到長度上限時說明內容可能不完整。
- **閱讀位置**：三個分頁各記一份，切到別的分頁再回來停在原處。畫面上的對話沒有變時（重畫、收起再打開、換條件、別的分頁有回覆）停在讀到的地方；有新的一則或多出另一串時，從剛到或還沒看的那則看起，沒有就從最後一則，回答比面板長時從它的開頭讀。由 `render` 一處判斷，呼叫端不指定。
- **問這頁**的備料（`IAiQuestionBriefer`，`page` 是頁面模組檔名）：

  | 頁面 | `query` | 備料 | 實驗性 |
  |---|---|---|---|
  | 風險日詳情 `record-detail` | `hostId`、`date` | `RecordDetailAiBriefer`（§9.3） | 否 |
  | 交辦單 `work-order-detail` | `id` | `WorkOrderAiBriefer` | 否 |
  | 儀表板 `dashboard` | `days` | `DashboardQuestionBriefer` | 是 |
  | 報表 `reports` | 該頁查詢參數加 `view`（`overview`／`effectiveness`／`category`，省略＝總覽） | `ReportsQuestionBriefer` | 是 |
  | 問題查詢 `records` | 該頁查詢參數，必須是 `view=issue` | `RecordsQuestionBriefer` | 是 |

  標實驗性的三頁在分頁旁有「實驗性」，輸入框下常駐「AI 可能答錯，數字請以畫面為準」。
  - **共同規則**：資料由該頁 API 的同一個服務取得，套提問者的可見範圍與能力；加總、排行與前期差異都是伺服器算好的，提示要求 AI 不自己加總換算，資料裡沒有的直說並指引到別頁。外部文字一律包在資料界線內。
  - **這頁沒有的資料去哪裡看**（`elsewhere`）：儀表板、報表、問題查詢三頁的回答下方列出另外兩頁的連結，由伺服器列出、與 AI 的文字無關；提示裡「哪一類資料在哪一頁」與這排連結出自 `PageQuestionBriefer` 的同一張表。
  - **依據的資料**（`basis`）：由產生提示的同一份內容列出，與 AI 的文字無關；只帶部分時寫「前 N 筆／共 M 筆」，服務沒有總數時只寫「前 N 筆」。風險日詳情不列（改以焦點標籤與「已取回現場事件 N 則」說明用了什麼）。
  - **先前對話**最多 4,000 token（`AiPromptParts.HistoryMaxTokens`，所有問法共用），超過從最舊的省略並註明，新問題一定保留：十輪問滿時對話本身就接近整個預算，不限的話資料會被擠掉。
  - **儀表板、報表、問題查詢**（`PageQuestionBriefer`）：頁面資料上限 6,000 token；超量從最後一個清單的尾端拿掉並註明。儀表板的待派、需要你處理、權限異動待確認、24 小時登入失敗，只有畫面看得到的人才交給 AI。報表只帶目前頁籤；增減取自回應裡算好的差，不能比較時只給本期數字與原因、不給前期；「顯示範圍」不是全部時，註明問題排行不受它影響。
    問題查詢只在「依問題」視角可問（只有它有全部結果的總數），其他視角說明原因並給切換鈕；帶總筆數與同一排序的前 20 筆。
  - **交辦單**：授權、成員可見範圍與數字沿用 `WorkOrderQueryService`，沒有檢視權的人得到與詳情頁相同的拒絕。帶問題名稱、處置參考、訊息樣本、成員狀態與說明、PRTG 佐證，以及同一台主機同一問題過去的結案說明；看得到整台主機的人帶完整歷史，只因交辦才看得到的人只帶頁面上的「上一件」。
    預設帶最嚴重的 3 台，提到成員主機名時改帶提到的（整詞比對，最多 3 台，追問時延續）；看不到的主機不會被帶出。說明欄的換行收成空白，不會多出一列。資料約 8,000 token，超過從尾端截斷並在 `basis` 註明。
- **找資料**（`FindQuestionBriefer`、`FindAnswerBuilder`）：一句話就是一組完整的條件，只看最後一句，不與目前條件疊加。句子的理解交給 AI，程式只做三件查表的事：日期換算、名稱在提問者可見範圍內比對、選項是否在清單上。
  - **條件清單**（`FindCatalogs`）：問題查詢與稽核各一份，同時用來組提示與檢查回覆；選項取自既有常數與稽核動作表，畫面上的條件或選項在清單沒有說明時 `FindCatalogGuardTests` 會紅。人在稽核頁且有 `ViewAudit` 才用稽核的清單，其他一律帶問題查詢；救援帳號沒有業務資料的檢視權，回 403。
  - **結果**：條件一律以該頁的網址查詢字串表示，本頁套用、還原、跨頁開啟共用；畫面的說明由前端依欄位組成。沒提到的用該頁預設並標「（預設）」；清單外、看不到的、句子裡沒出現過的字都丟掉並說明，AI 寫的文字不會原樣出現在回答裡。
    提到的條件全部不能用時整句不套用，不拿一組預設換掉使用者原本的條件；帶了某視角不支援的條件時改視角並說明。
    依問題以外的視角篩的是日風險等級，站台設定不顯示的等級在那裡選不到，不帶入並說明；連預設的高、中也只帶顯示中的。
  - **名稱比對**：完全相同優先，其次是包含（包含時說明帶入的是哪一個）；完整的 IPv4 只認完全相同。符合多個時列出讓使用者選（最多 8 個，另有「全部」；帳號只能選一個），一次只問一個名稱。
    問題查詢的主機與群組是任一符合就列出，所以提到「業務部的 WEB01」時主機先在提到的群組裡找，找得到就不帶那個群組並說明，另外提到的群組照帶；兩者都帶入時說明是任一符合。
  - **日期**（`FindDates`）：代碼（今天、上週、上個月、去年…）與「最近 N 天」由程式換算；使用者寫的日期照抄後換算，沒寫年份取今天以前最近的一次，結束日期接在開始之後（跨年也算）。結束早於開始時整句不套用。
    句子裡沒有的日期是 AI 自己算的：句子已經用期間表示時不採用，沒有別的依據時採用並請使用者確認。期間是月或年時，AI 寫的若是其中的一段（「上個月五號」）也採用並請使用者確認，因為沒有別的欄位可以填到日。只寫結束日期時，問題查詢往前看 7 天、稽核往前看 90 天；稽核不限日期又有其他條件時，說明只查得到近 90 天。
  - **套用**：在目標頁直接套用、閃一下被改的條件；「還原」回到帶入前的條件，只有最近一次帶入的才有，而且那組條件還在畫面上（排序、翻頁與多選的先後不算）才給——自己又改過條件、或換頁再回來已經是別的條件，就改給「帶入條件」，不讓還原蓋掉後來改的。其他頁給「開啟問題查詢」；回覆指到這一版不認得的頁面時只列條件、不給按鈕。
  - **句子測試集**（`LogForesight.Tests/Fixtures/find-sentences.json`，`FindSentenceTests`）：對真實模型的那一筆預設略過，以 `LF_FIND_AI_URL`、`LF_FIND_AI_MODEL` 指定模型才跑，輸出答對率與答錯的句子；換模型或改提示後重跑。

## 10. 資料模型與儲存層

### 10.1 本文件新增的邏輯模型（DB-SPEC 未含；欄位級定義，遵守同一套可移植規則）

以下為邏輯模型，實體存於 `lf_blobs`／`lf_log_lines`（見 §10.2），不是同名的獨立資料表。

```
lf_user_groups        group_id PK / group_name UNIQUE / role('user'|'dev'|'manager'|'admin') / builtin bool / active bool
lf_user_group_members user_id FK + group_id FK，PK(user_id, group_id)
lf_host_groups        group_id PK / group_name UNIQUE / active bool
lf_host_group_members host_id FK + group_id FK，PK(host_id, group_id)
lf_group_access       user_group_id FK + host_group_id FK / granted_at，PK(user_group_id, host_group_id)
lf_host_owners        host_id FK + user_id FK，PK(host_id, user_id)

lf_rule_seeds         rule_id PK / seed_version int / content_json text        -- builtin 規則原廠快照（回復預設用）
（lf_rules 增列 modified_by bigint NULL / modified_at timestamp NULL）

（執行紀錄不是獨立實體表：`lf_log_lines` 的 `log_key='batch_runs'`／`'batch_run_logs'` 每列一筆 JSON，同一 RunId 取最後一列，欄位見 docs/DB-SPEC.md）

lf_import_logs        import_id PK / user_id FK / kind / file_name / added_count / updated_count / detail_json / created_at

lf_audit_logs         audit_id PK / occurred_at / user_id FK NULL / account NOT NULL('(system)'=系統行為) /
                      action / target_kind NULL / target_id nvarchar(100) NULL / summary nvarchar(500) /
                      detail_json text NULL / ip_address nvarchar(45) NULL / result('ok'|'denied'|'failed')
                      索引：(occurred_at)、(user_id, occurred_at)、(action)；append-only，介面僅 Append/Query
```

交辦單兩表 `lf_work_orders`／`lf_work_order_events` 與 `lf_issue_cases` 的新欄位（`work_order_id`、
`source_name`／`source_key`／`event_id`、`day_sync_pending`／`day_sync_intent`、`cancelled`）
欄位級定義與部分唯一索引的理由見 [DB-SPEC.md](DB-SPEC.md) §A。

DB-SPEC 沒有 `lf_user_host_map` 與 `lf_users.is_admin`（可見範圍與管理權由群組制決定）；
`lf_record_handling.handler_id` 的「自動帶入負責人」規則：負責人唯一→自動帶入
（稽核 account=`(system)`），多人或無→留空待 `Assign`。

### 10.2 儲存介面（Core）

下表的「儲存 key」指 `lf_blobs`（整份 JSON 文件，一列一 key）或 `lf_log_lines`（append-only，
同 key 多列）裡的 key；
`StorageBackend` 是唯一路由點（key 名稱與寫入者見程式碼註解，本表為對照速查）。

**處理狀態三份為真表**：
`record_handling`／`issue_handling`／`issue_cases` 以
`lf_record_handling`／`lf_issue_handling`／`lf_issue_cases` 正規化表儲存（非整份 blob）。判準是**成長維度**——
這三份隨「主機數 × 天數」成長（6000 台 × 90 天下 issue_handling 約 324 萬列，
整份序列化會撞上 .NET 的 2 GB 單一物件上限），其餘 blob 隨組織規模成長（數千筆上限內），
維持整份型不變。介面未變，呼叫端零修改；舊 blob 於首次啟動自動遷入並**保留未刪**。

| 介面 | 儲存 key（blob＝整份型／log＝append-only／表＝正規化真表） | 寫入者 |
|---|---|---|
| `IAnalysisRecordReader/Writer`（既有） | `lf_daily_records`／`lf_top_issues`（正規化表，非 blob；後者同時是問題聚合的事實表） | 批次 |
| `IReportSink` / `IReportReader`（批次寫、Web 讀全文） | `lf_reports`（正規化表；一主機日一種報告一列，同日重跑就地取代。讀取以「主機×日期×種類」自然鍵反查，不依賴紀錄存下的參照） | 批次 |
| `IUserStore` | blob `users`（`DispatchPaused` 只經 `SetDispatchPaused` 寫入） | Web |
| `IUserGroupStore` | blob `user_groups`（`DispatchPool` 只經 `SetDispatchPool` 寫入） | Web |
| `IHostStore` | blob `hosts`（含群組/負責人參照，`SaveByName`／`SetGroupsBatch`／`SetOwners` 直接改本文件內的清單） | Web＋批次（批次僅 upsert host_name/last_report_at） |
| `IHostGroupStore` | blob `host_groups` | Web |
| `IGroupAccessStore` | blob `group_access` | Web |
| `ISentinelStore` | blob `sentinels`（NetIQ Sentinel 連線設定，密碼欄位存密文；CRUD UI 在 `/admin/netiq`） | Web |
| `NetiqOptionsStore` | blob `netiq_options`（單一物件：Sentinel 查詢節流參數，`/admin/netiq` 維護） | Web |
| `ISystemSettingsStore` | blob `system_settings`（單一物件：未處理計算等級／AI 位址＋金鑰／補充與留存天數／郵件通知 SMTP 設定＋密碼，`/admin/settings` 維護） | Web＋批次讀 |
| `WorkOrderOutboxStore` | blob `work_order_outbox`（單一物件：交辦通知待寄項目，key 由種類、單號、收件人、入列時間 ticks 組成；入列時間為本地時間，上限 2 萬筆，超過時丟棄最舊的並記警告與健康狀態；寄送規則見 §9.4b「通知」） | Web＋批次（夜間派工入列） |
| `MailNotifyStateStore` | blob `mail_notify_state`（單一物件：每日／每週摘要上次寄送日、高風險即時通知與執行摘要各自的已寄 host+date 去重集合（`UrgentSentKeys`／`SummarySentKeys`，皆隨 `RetentionDays` 清理）、收件人跨輪連續失敗次數（`RecipientFailureStreaks`，儲存郵件設定時整份清空）、管理者提醒的上次提醒日（`AdminReminderLastSent`）、上報信沒有收件人的單（`NoRecipientEscalations`，最多 200 筆）與最近一趟派不出去的問題（`LastUnassignable`）、先落庫再寄的即時通知意圖 `UrgentOutbox`、郵件貢獻帳本（已寄 `AcceptedMailContributionReceipts`、舊格式保留 `HeldLegacyMailContributionReceipts`，皆 45 天清理；寄送中預約 `MailContributionReservations`，`reserved` 逾 5 分鐘釋放、`attempted`／`unknown` 不自動釋放；三者合計上限 12,000 鍵，預約失敗時鍵已被佔用記 Info、滿載記 Warn）、交辦摘要各時刻最後寄出日 `WorkOrderDigestLastSentSlots`、資料過期警示旗標與日期） | Web |
| `IRecordHandlingStore` | **表 `lf_record_handling`**（快照）＋log `handling_log`（歷程 append；含 `IssueKey`／`IssueLabel` 兩欄，記錄問題層級標記是對哪個問題，見 §9.3-#6） | Web＋批次 |
| `IIssueHandlingStore` | **表 `lf_issue_handling`**（問題層級狀態，方案 B） | Web＋批次 |
| `IIssueCaseStore` | **表 `lf_issue_cases`**（問題案件，跨日處理歸屬；交辦單成員） | Web＋批次 |
| `IWorkOrderStore` | **表 `lf_work_orders`／`lf_work_order_events`**（交辦單與事件，§9.4b；清單、看板、處理人摘要皆單句 SQL 聚合） | Web＋批次 |
| `IIssueAggregateQuery` | 表 `lf_top_issues`（唯讀聚合：問題 → 主機數／期間跨度／出現密度／總次數） | 查詢面，不寫入 |
| `INoiseMarkStore` | blob `noise_marks`（已知雜訊記憶，主機＋簽章為鍵） | Web |
| `IIssueOwnerStore` | blob `issue_owners`（`IssueProfile`：問題負責人＋機房結論＋靜音區間 `Mutes`，(Source,EventId) 為鍵、OrdinalIgnoreCase 去重；`/admin/issue-owners`「問題負責與靜音」頁維護；負責人、結論、靜音各入口以 `Update` 在同一互斥區塊內只改自己的欄位，`Upsert` 只用於整列覆寫） | Web |
| `SetupWizardStateStore` | blob `setup_wizard_state`（單一物件：跳過的步驟 id 集合＋精靈入口隱藏旗標） | Web |
| `PermissionChangeStore` | **表 `lf_permission_changes`**（異動與確認狀態同一列，見 docs/DB-SPEC.md）。舊 log `perm_changes`／blob `perm_confirms` 僅為升級遷移來源，保留不刪 | 分析寫異動、Web 寫確認狀態（條件式原子更新） |
| `PermissionSnapshotStore` | blob `permission_snapshot` | 批次寫、批次讀，Web 不碰 |
| `IKnownIssueRuleStore` / `IRuleSeedStore` / `ISuppressionStore` | blob `rules`／`rule_seeds`／`suppressions` | Web＋批次 |
| `BatchRunStore` | log `batch_runs`、`batch_run_logs` | 批次 |
| `IImportLogStore` | log `import_logs`（CSV 與 NetIQ 掃描匯入共用同一份紀錄） | Web |
| `AuditLogStore` | log `audit` | Web |
| `AiCacheStore` | blob `ai_cache`（Web AI 加值輸出快取） | Web |

### 10.3 資料庫影響檢查

報表與下鑽設計（§8.3、§8.4、§9.6）對 schema 的逐項檢查結論：

| 呈現需求 | 資料來源 | 結論 |
|---|---|---|
| KPI 卡與前期對比、趨勢折線、主機排行 | `lf_daily_records` 日期範圍聚合（既有索引） | 無影響，Repository 查詢期計算 |
| 處理進度、逾期下鑽 | `lf_record_handling`（`status`/`due_date` 索引既有） | 無影響 |
| 跨主機同簽章查詢 | `lf_top_issues (event_id, source_name)` 索引既有 | 無影響 |
| 登入失敗 24h 卡 | `lf_audit_logs (action)` 索引既有 | 無影響 |
| **類型分布圖（類別×嚴重度堆疊）、severity 下鑽篩選** | `lf_top_issues`（問題列自帶類別與嚴重度） | 無影響，類別×嚴重度由 `CategoryAggregator` 在查詢時自 `lf_top_issues` 聚合，沒有獨立的類別表 |

**類別彙總**：計算定義為 Core 的**純函數 `CategoryAggregator`**（問題列 → 各類別含嚴重度分解的彙總列），
單元測試直接覆蓋；Web 的記錄詳情（`RecordDetailQueryService`）與清單（`RecordListQueryService`）
查詢時呼叫同一個函數，所有呼叫端因此得到逐位一致的數字。分析邏輯與 schema 都不需為此修改。

**API 影響**：`api/records` 有兩個選用參數——`severity`（以問題的嚴重度過濾）與 `overdue`
（對照 `lf_record_handling.due_date` 與問題層級處理狀態判定；只在明細視角生效，見 §9.2 篩選支援矩陣），
§8.4 下鑽表格的目標 URL 全部由既有參數加此二參數覆蓋。

### 10.4 blob 併發防線

`EfJsonBlobStore.Mutate` 的「讀→改→寫」在 SqlServer 預設隔離等級下，本身擋不住更新遺失
（兩行程同讀舊值、後寫蓋先寫）；SQLite 因資料庫級寫入鎖＋busy 重試沒有這個問題，但正式環境走的是 SqlServer。

**對策**：`lf_blobs.UpdatedAt` 設為 EF `ConcurrencyToken`。帶著過期內容寫入的一方會被
資料庫拒絕（`DbUpdateConcurrencyException`，屬 `DbUpdateException`）並交由 `EfJsonBlobStore.Mutate`
既有的重試迴圈（最多 5 次、遞增退避）重新開交易讀最新值、重算、再寫一次——批次與 Web
併發寫入同一份 webdata 文件時，不會有一方的變更被靜默蓋掉。CSV 匯入的 all-or-nothing
由 `Mutate` 的單一交易（`BeginTransaction`/`SaveChanges`/`Commit`）保證。

（SqlServer provider 啟用 `EnableRetryOnFailure` 後，execution strategy
與使用者自開交易不相容，`Mutate` 的交易段已包進 `CreateExecutionStrategy().Execute(...)`，
且每次執行策略重試都用全新 `DbContext`——Sqlite 上是 no-op（`NonRetryingExecutionStrategy`），
上述樂觀鎖重試語意不變。）

### 10.5 SQL 後端（全資料走 SQL；Sqlite 為預設）

`Storage.Type` **二選一**，`StorageBackend` 是唯一路由點，呼叫端（Program.cs／LogAnalysisService／Web DI）不需修改：

- **`Sqlite`**（預設）：測試/開發用的單一 `.db` 檔真資料庫。
- **`SqlServer`**：正式環境（2000 台量級）。

設成其他值一律於啟動時報錯，不會靜默退回預設。

**全部資料走資料庫**：

- **分析紀錄**：`lf_daily_records`（正規化列＋full-record JSON）＋`lf_top_issues`（跨主機篩選子列）。
- **webdata 各 store** 透過兩個共用類別走 DB，store 的業務邏輯（續號、回填、查詢）與後端無關：
  - `EfJsonBlobStore`（整份型 store → `lf_blobs`，一列一 key）
  - `EfJsonLogStore`（append-only store → `lf_log_lines`）
- **provider 中立 LINQ**：SQLite in-memory 上跑同一組合約測試驗證兩後端語意逐位一致——正式是
  SQL Server、測試是 SQLite，同一份測試護航。合約基底：
  `AnalysisRecordStoreContractTests`（批次讀寫）、`AnalysisRecordQueryContractTests`（Web 查詢）、
  `AnalysisRecordStoreHostScopeContractTests`（ownerHost 歸戶）、`HostStoreContractTests`／
  `UserStoreContractTests`（webdata）、`KnownIssueRuleStoreTests`／
  `SuppressionStoreContractTests`／`RuleBootstrapperContractTests`
  （規則與抑制），另有 `EfWebdataStoreTests` 驗 blob/log 代表型往返。**新增 store 時，
  SQLite 合約測試為必要項**。
- 表由程式首次啟動時 `EnsureCreated` 自動建立；對**既有** DB 的欄位/索引增補由 `SchemaUpgrader`
  （自製冪等 DDL，見 [DB-SPEC.md](DB-SPEC.md)「Schema 升級機制」）在 EnsureCreated
  之後接手——不用 EF Migrations。SQLite 的資料庫在 `{DataRoot}\Db\logforesight.db`
  （`ConnectionString` 留空時的預設落點，子資料夾由 `StorageBackend` 自動建立）。
- 每個 SQL 操作落 `[SQL]` NLog（條件/筆數/時間），供在可執行環境中透過 log 診斷。

### 10.9 執行模式與舊日重新分析

「立即執行」modal 的**執行模式**下拉選單（`TriggerRunRequest.RerunMode`，`#run-now-rerun-mode`）
決定這次執行要不要重新分析**已經有紀錄**的日子。規則更新後要把新規則
回溯套用到過去，就是走這裡——**規則變更本身只影響之後的分析**。

| 值 | 選項文字 | 重跑哪些既有主機日 | 畫面 |
|---|---|---|---|
| `None` | 只補跑失敗或未執行（預設） | 補缺日／失敗日；既有不完整 NetIQ 父日重新取數，資料不足保留原判定 | 無破壞性警示 |
| `Unhandled` | 重新分析未處理的日子 | 該主機日在 `lf_issue_handling` **無任何列**，且整天的紀錄沒有或是 `open` | `alert-warning` |
| `UnhandledAndAssigned` | 重新分析未處理與處理中的日子 | 該主機日**無結案類的問題列**，且有進行中的問題（in_progress／observing／escalated）或整天不是結案類 | `alert-warning`＋送出前 `confirmAction` |
| `All` | 全部重新分析（含已處理完的） | 窗口內全部既有日，不過濾 | `alert-danger`＋送出前 `confirmAction` |

- **判準是有人留下的紀錄**：問題層級（`IIssueHandlingStore`）加整天的（`IRecordHandlingStore`），不走日層級狀態推導
  （`DayHandlingDerivation`）。結案類的定義單一來源是 `IssueHandlingStatuses.IsClosed` 與 `HandlingStatuses.Unresolved`
  （`RerunDateFinder` 不得自列狀態字串）。混合日（同日有結案也有未處理）只有 `All` 會重跑；曾經指派又取消、整天仍是處理中的日子
  `Unhandled` 不重跑；整天的問題全部靜音而沒有任何紀錄的日子，兩種模式都重跑。
- **送出鈕與日期**：三種重新分析模式的送出鈕是危險樣式、文字為「刪除並重新分析」；警示與確認框寫出起訖日與天數，NetIQ 主機、本機各一行
  （只有一邊會跑時只寫一行）。日期由 `run-preview` 回傳（`rerunFrom`／`rerunDays`、`localRerunFrom`／`localRerunDays`、`rerunTo`），
  瀏覽器不自己算；送出前再取一次，讀不到就不送出。
- **候選日挑選**：`RerunDateFinder.Find` 只回傳窗口內**已有紀錄**的日子（沒有紀錄的屬缺漏日，
  仍由 `MissingDateFinder` 負責），處理狀態以兩個 store 的 `GetMany` 各一次批次取回、不逐日查。
  兩者聯集去重後由舊到新逐日分析。
- **回望天數是單一欄位**：`TriggerRunRequest.BackfillDays`（`#run-now-backfill`，選填）同時決定
  缺漏補跑與重新分析的窗口——兩者找的是同一條時間軸上互斥的兩半（沒紀錄的補、有紀錄的依模式重跑），
  沒有任何模式需要兩個不同的天數。**本機主機與 NetIQ 主機都適用**。留空＝沿用 NetIQ 維護頁設定的
  回望天數；本機留空時維持既有預設（已有紀錄用趨勢窗口、首次執行用 `InitialHistoryDays`）。
  夾在 `NetiqOptions.GetEffectiveBackfillDaysLimit(RetentionDays)` 內，API 超限回 400 不靜默 clamp、
  前端另擋下界（<1）；兩條路徑的天數在 `AnalysisOrchestrator` 內**再夾一次**（防設定被事後調小——
  `NetiqPipelineService.ResolveLookbackDays` 只夾 `MaxBackfillDaysLimit`，保留期上限由呼叫端負責）。
- **逐日就地取代，不整批預刪**：原始事件不存 DB，整批預刪會把「舊結果尚在、新資料取不到」的日子
  變成永久空洞。刪除**緊貼寫入之前**（本機在 `LogAnalysisService.AnalyzeDayStatisticalAsync` 的 `replaceExisting`
  分支、NetIQ 在 `BuildStatisticalRecordAsync` 之後）——分析途中拋例外（AI 逾時、取消）時舊紀錄還在。
- **什麼時候保留原結果不取代**：`HostDayPostProcessor.ShouldRetainExistingDay` 是兩條路徑共用的單一
  判準——來源零事件、該日取數不完整（來源已滾掉部分事件／查詢被截斷）、來源降級（本機頻道存取被拒）
  三者之一即整天跳過並計入保留申報。NetIQ 端整批查詢失敗的主機日走既有失敗計數，紀錄同樣不被刪除，
  但不計入保留申報。
- **落庫之後的後續步驟只有一種順序**：本機與 NetIQ 兩條路徑在分析紀錄寫入後都呼叫 `HostDayPostProcessor.RunAsync`，
  順序固定為：計時紀錄（NetIQ 才有）→ 工作流父紀錄登記（指紋 `HostDayWorkflowFingerprint.ForParentRecord`，不含 PRTG 併入的內容）→
  併入 PRTG finding → 不需要 AI 時補定案報告 → 工作流 PRTG 腿 → 結果計數 → 案件掛接與夜間派工 → 風險 log 暫存 → 權限異動（NetIQ 才有）。
  PRTG 併入必須在案件掛接與結果計數之前（案件吃記憶體的 TopIssues，計數吃上調後的風險與報告參照）；
  父紀錄登記、PRTG 腿、案件掛接、風險 log 暫存、權限異動失敗只記警告，不使已保存的分析紀錄作廢。
  `HostDayPostProcessorOrderTests` 以步驟觀察點與原始碼守門確保這些步驟只由 `HostDayPostProcessor.RunAsync` 依固定順序呼叫。
- **不會被刪除的東西**：處理狀態（`lf_issue_handling`／`lf_record_handling`／`lf_issue_cases`）、
  首見日（`lf_issue_first_seen`）、郵件已寄鍵。處理狀態的鍵是 `(host, date, issue_key)`，
  重跑後同一個問題自動接回既有結論；新規則不再產生該問題時，該處理列成為孤兒列保留在歷史中。
- **AI 不自動重跑**：重跑寫入的日子照一般新分析日的規則決定 `AiPending`，不主動為整個窗口花 AI token。
  要補 AI 走模式 `None`（「只補跑失敗或未執行」），兩個模式互補。
- **郵件不重寄**：`{HostId}|{date}` 已寄鍵未清除，重跑在舊日子挖出的高風險**不會**逐日通知，
  使用者靠執行申報得知（見下）。
- **申報**：兩條路徑都在執行摘要輸出「重新分析 N 天／保留原結果 M 天（來源已無資料）」，
  本機走 `runRecorder.Milestone`，NetIQ 併入 `NetiqPipelineResult`（`RerunDaysAnalyzed`／`RerunDaysRetained`，
  後者也計入進度條分子）。
- **自動排程永遠不進入重跑模式**：排程輪詢自組的 `RunRequest` 不帶重跑欄位（預設 `None`），
  由測試鎖住——破壞性行為只在有人看著的手動觸發發生。
- **run-preview 不預估重跑量**：重跑模式下預覽回報符合範圍的主機台數與起訖日期，重跑模式下**不預估**「將重跑幾個
  主機日」——那需要逐主機掃描既有紀錄與處理狀態，3000 台規模下的預覽查詢成本不成比例。實際影響數
  在執行後由申報給出。
- **接線注意**：`RerunMode` 在 DTO 上必須標 `[JsonConverter(typeof(JsonStringEnumConverter))]`：
  前端送字串、站台未全域註冊字串列舉轉換器。`TriggerRunRequestBindingTests` 以 JSON 綁定路徑鎖住。
- **`OnlyMissingOrFailed` 與 `RerunMode` 互斥**：同時指定回 400（前者是模式 `None` 的語意）。

## 11. 稽核與執行監控寫入規範（開發時逐條遵守）

### 執行紀錄只收自己這趟的事件

執行紀錄的 NLog target（`RunLogCapture` 的 `RunLogTarget`）是**全行程唯一的常駐 target**，掛一條 Warn 以上規則：
站台啟動時（`Program.cs`）安裝一次，`BatchRunRecorder` 建構時冪等補裝，之後全域設定的規則數與 target 數不隨執行增減。
夜間批次一跑就是數小時，這期間站台仍在服務——不過濾的話，使用者開頁面觸發的慢 SQL、儀表板互動 AI 的逾時、
AI 分析排程的失敗，全都會被記進「這趟取數執行」的執行詳情，並讓它被判成「有警告」。

因此 recorder 建立時登記自己（`RunLogCapture.Register(token, …)`）並推入 `ScopeContext.PushProperty("lf_run_scope", token)`
（`token` 是該 recorder 實例的 GUID 識別碼，不是 runId——不同 store 可能配出相同 runId），
target 的 `Write` 依 scope 識別碼分派給對應的 recorder，**沒有識別、識別為空字串、識別未登記或已登出的事件一律丟棄**
（完整診斷仍在 `logs\logforesight.log`）。同一行程同時有取數與 AI 兩個 recorder 時各認各的；範圍內以
`Task.Run`、`Parallel.ForEachAsync` 開出的工作沿 `AsyncLocal` 繼承識別，警告進同一趟。

**寫入與記錄解耦**：`Write` 只在記錄的執行緒上做記憶體內的 `WarnCount`／`ErrorCount` 計數並把事件放進該 recorder 的
有界佇列（`RunLogQueue`，未寫出的擷取事件上限 2000 筆），由專屬背景執行緒依序寫庫——記錄呼叫不等資料庫，
所以交易內、持鎖中記警告不會與寫入互鎖。里程碑與執行輸出等 recorder 親自寫的行走同一條佇列（保有先後順序，不受上限約束）。
`Finish` 在寫結束列前停止收件並排空佇列，回傳時所有已記錄的行都已落庫；結束後才記的事件不收。
佇列滿時新來的擷取事件被丟棄並累計（計數不受影響，只少診斷行），寫入端補一筆 Warn 說明
（logger `RunLogCapture`，「寫入佇列已滿……有 N 筆警告以上紀錄沒有寫進這趟執行紀錄」），並計入該趟 `WarnCount`。

> **`ScopeContext` 是 `AsyncLocal`：只沿非同步呼叫鏈往下傳，不會往上傳。**
> recorder 因此**必須在涵蓋整趟執行的方法本體內建構**（現況是 `AnalysisOrchestrator.RunAsync`）。
> 若搬進一個被 `await` 的輔助方法，scope 會在該方法返回時消失，
> 整趟的 Warn 全部靜默丟失且沒有任何訊號。已有測試釘住這條。

**慢 SQL 例外**：logger 名稱為 `SqlPerformanceMonitor` 的 Warn **照常寫入執行詳情**
（排查慢查詢仍需要），但**不遞增 `WarnCount`**——資料層效能告警與「這趟分析有沒有問題」
是兩件事。Error 以上不給豁免。判定用 logger 名稱，**不得用訊息內容比對**
（訊息是給人看的文字，改文案會讓豁免靜默失效）。

**AI 分析排程同樣走 recorder**（建構時帶 `jobType`），它的 Warn 因此進得了自己的執行紀錄。

**AI 契約失敗的錯誤訊息附回覆片段**：`ChatJsonAsync` 最終失敗時，訊息在「AI 回覆不是合法 JSON 或格式不符契約」
之後附上最後回覆的前 300 字（換行與連續空白摺成單一空白、超長截斷加「…」、空回覆寫「（空回覆）」）。
沒有這段，異常彙總裡幾百筆同樣的一句話無從判斷是模型能力還是 prompt 問題。**不附 prompt**。

**警告等級**：「模型回了但格式不合格」是 Warn（`ChatJsonAsync` 最終失敗，主機日降級完成），「AI 服務不通」是 Error（傳輸層失敗、`LogAnalysisService` 主分析完全失敗）。PRTG 與 Sentinel 的「略過憑證驗證」提醒是 Info（刻意設定，不讓每趟都變「有警告」）；Security 記錄檔讀不到是真的偵測盲區，維持 Warn，執行站台的帳號加入「Event Log Readers」群組並重新啟動站台服務後才會消失。結束代碼非 0 的取數趟次至少有一行 Error 說明原因（`UnsuccessfulRunError`，僅在本趟非成功且沒有任何 Error 行時寫入）。

**取數前憑證前置檢查**（`CredentialPreflight`，logger 名稱 `CredentialPreflight`）：`AnalysisOrchestrator.RunAsync` 在三路分析之前，對 `SecretInventory` 中「這趟用得到」的密文逐筆試解（`CryptoHelper.TryDecrypt`），解不開的寫一行 Warn「取數前憑證檢查：下列憑證無法用目前金鑰解密，本趟略過：…」並在執行輸出留一行 ⚠。**只寫 Warn、不寫 Error**：Error 會讓只跑本機分析的趟也被判 failed；失敗的那一路由該路表達（NetIQ：不建 client、不送請求，這一趟對該 Sentinel 轄下主機原本會排進計畫的主機日（缺漏日經續跑規則、聯集重跑日，與正常路徑同一份算法）計為失敗並標未完成；沒有這種主機日時只有這行警告、不計失敗；PRTG：`disabled` 加原因）。檢查本身擲例外只記 Warn，不中斷分析。此 logger 計入 `WarnCount`。啟動時 `CryptoKeyBootstrapper.ProbeSecrets` 對同一份清單逐筆試解一次，使健康頁在第一個夜間取數之前就顯示降級，不改任何資料。

**不計入 `WarnCount` 的 logger** 只有 `SqlPerformanceMonitor`、`AiJsonDiagnostics` 與 `AIServiceAttempt`（`BatchRunRecorder.IsWarnCountExemptLogger`，執行監控頁的異常彙總與診斷匯出的 `excludedFromWarnCount` 共用這個判定）。`AiJsonDiagnostics` 見 §9.10「診斷資料匯出」；`AIServiceAttempt` 是 AI 單次嘗試層級的失敗（JSON 解析失敗、內容檢查未通過、傳輸層第 n 次失敗、網路層第 n 次重試），重試本來就會處理，「最終失敗」由 `AIService` logger 照計；這些行仍寫入執行紀錄，診斷匯出的 `failureHistory` 兩個 logger 都算。

1. 所有**寫入類** Service 方法完成業務寫入後呼叫 `IAuditService.Append(...)`；動作代碼清單
   依定案（auth/handling/perm_confirm/rule/admin/import 六類；交辦單 `work_order_*`、
   派工旗標 `group_dispatch_pool`／`user_dispatch_paused`、問題靜音 `issue_mute`／`issue_unmute` 歸 handling 與 admin；另有排程作業
   `schedule_*` 與 NetIQ 診斷 `netiq_probe_run`——後者雖是查詢，但屬對 Sentinel 的主動查詢
   操作，比照寫入記錄；全站資料離站的匯出同樣記錄：`calibration_export`、`prtg_data_export`、`run_diagnostics_export`；PRTG 診斷隔離匯入的完成與放棄記 `prtg_data_import`）。查詢/瀏覽不記。新增動作代碼時 `AuditQueryService.ActionNames`
   的中文對照表**必須同 commit 補上**——漏了不會壞，但稽核頁會顯示原始代碼字串。
2. `summary` 在寫入當下組好人話（含對象名稱與前後值摘要）；欄位級對照放 `detail_json`。
3. `PermissionFilter` 攔下的 403 寫 `result='denied'`。
4. **稽核/執行紀錄寫入失敗不得中斷業務操作**——catch 後寫 Web 端 NLog（`logs\web.log`），照常回應。
5. 批次端：啟動先寫 `batch_runs`（FinishedAt 為空），頂層階段結束時追加快照，結束時回填；進 store 的只有
   Warn 以上＋固定 Info 里程碑；訊息自帶脈絡（處理日期＋階段）。NLog 檔案 log 職責不變。
6. 保留：各類資料的保留期與預設值見 §9.9b 項次 4 與 [DB-SPEC.md](DB-SPEC.md)「保留策略」（稽核 730、執行歷程 120、業務資料 180、原始事件內容 120，皆可調且下限 90）。

## 12. 測試策略

- **合約測試**：每個新儲存介面一組合約測試（`AnalysisRecordStoreContractTests` 等），在 SQLite 上跑；
  SQL Server 以 `ToQueryString` 驗證 provider 翻譯，不連線實機。
- **Service 單元測試**：注入 in-memory store 假實作，覆蓋授權範圍過濾（user 看不到未授權主機——
  **每個查詢型 Service 至少一條此測試**）、指派/狀態變更的能力規則、CSV 預覽的錯誤判定、
  規則儲存驗證、稽核有寫入。
- **Filter 測試**：`PermissionFilter` 對能力不足回 403＋稽核。
- 前端不建自動化測試（原生 JS＋薄渲染層，人工驗收；防廢棄考量下不引入 JS 測試工具鏈）。

實作進度與各階段過程中的定案細節、SCALE-2000 施工紀錄、開放事項彙整見 docs/archive/HISTORY.md。

### PRTG 設定與範圍的版本守門

一般設定與 PRTG 專屬 PUT 要求 `expectedRevision`（來自 GET 的 `revision`）；缺值回驗證錯誤、舊值回 409。PRTG 頁衝突對話框提供「保留目前輸入」及「重新載入」。
人工對應／排除另帶 `expectedScopeRevision`，過期回衝突；批次遇競爭停止後續並列明已成功項目。全站對應／排除須全站主機維護範圍，案件授與不成立。
PRTG 維護頁在取數範圍版本（`scopeRevision`）載入完成前，排除 IP、移除排除、移除人工對應、單台指派、衝突指派、批次指派
六個寫入點一律先經 `requireScopeRevision()`：未載入就 toast「取數範圍尚未載入完成，請稍候再試」並中止，
不送出帶空版本的請求（`FrontendMiscUiTests` 逐一守門）。

### PRTG 快照待寫狀態

鏡像狀態 API 回傳 `snapshotPendingSamples`，PRTG 維護頁顯示「等待寫入 N 筆（含本小時樣本）」。`snapshotSkipReason` 有值時以警告色顯示暫停原因；
本機復原檔損壞／不可寫、容量不足均停止後續快照採集，不計為 PRTG 連線失敗。檔案處理見 DB-SPEC「快照待寫 journal」。
鏡像狀態 API 另回 `snapshotJournal`（停止與否、停止原因碼、可否封存、待寫筆數與其中 30 日期限內筆數、最早／最晚樣本、封存位置）與 `snapshotAlert`（none／stopped／no-recent-success）。
停止原因為資料庫識別不符或來源位址變更時，「數值快照」那一行旁出現「封存舊待寫資料並重新開始」（`Maintain` 且 `ViewAll` 才顯示），確認對話寫出會放棄的筆數、時間範圍與封存位置；其他原因只顯示說明。自動與手動封存的規則見 PRTG-SPEC §3b。

### NetIQ 取數嘗試與補跑

最新 NetIQ 取數嘗試按主機日耐久保存，排程總表依來源日期呈現失敗／停止／部分取得／部分取得，保留上次結果／執行中；未知或損壞紀錄明示警告（`netiq_attempt_ledger_invalid`）。
補跑預覽另按日批次核取數狀態，失敗或不完整的既有父日仍列入補跑；空資料／截斷的重試保留既有分析並顯示警告，完整非空補跑才取代舊父日。
新嘗試的回執與父列資格在同一交易更新，排程總表與補跑預覽讀取一致狀態。


**排程續跑**（手動走模式選單，不走這條）：重查判定收斂在 `NetiqAttemptStatus`。回望窗內照舊；窗外往回最多 7 天（不超過保留期），只補帳本最新狀態為失敗、未完成、停止或待複查的主機日，從沒嘗試過的舊日子不補，成功的不動。**沒開始的主機日也留回執**：窗口到點時已列入計畫但沒送出查詢的主機日記 `stopped`，Sentinel 憑證解不開或整台失敗時，常態回望內未完成的主機日記 `failed`；否則隔天落在回望外就不會補。手動趟不寫。**空資料**：沒有舊紀錄、回 0 筆且未截斷時不寫父紀錄、帳本記 `empty-once`，下一趟再查一次，第二次仍空才寫成功。
排程趟對距上次嘗試未滿 `ScheduleCalculator.EmptyRecheckGap`（60 分）的待複查主機日不送查詢、帳本與重查次數不動（同一晚的失敗續跑不會把它們提早定案）；
這趟結束時仍待複查的主機日數（本趟新記＋延後）寫進執行紀錄 `NetiqEmptyPending`，由同窗口續跑接手（見「多窗口續跑」）。**自動重查上限**（帳本每個主機日只留最新一列，累計隨回執寫入，同一趟多筆只算一次）：失敗類每天 2 趟（隔天歸零，服務恢復後會自動補回）、截斷類累計 2 趟（重查結果不會變）；達上限後單日明細顯示「已放棄自動重查，請手動補跑」，補跑預覽不受限。空資料待複查不計入上限（`AutoRetryExhausted` 對 `empty-once` 恆為 false）：它的下一次查詢一定定案，另有複查間隔節流——算進去的話，先失敗、續跑回 0 筆的主機日會讓為它排的複查趟整趟空轉。帳本讀不到時本趟退回只看回望窗。
### PRTG 待重評清單、案件證據與報告補寫

- 待重評清單（`GET api/prtg/risk-review`，PRTG 維護頁）在 SQL 授權後分頁 50 筆；未知不算正常。案件保留最小 PRTG 證據（`prtg_evidence_json`），原分析連結限整台主機可見者。
- 風險日詳情與主機時間軸帶 nullable `RiskReportPending`：整台主機授權者取得保存值，僅問題授與者取得 null；待補時說明背景重試，時間軸標記附 title／aria。

### PRTG 範圍清除作業

範圍外資料清除先預覽，五分鐘內由原操作者確認；`api/admin/settings/prtg-scope-purge/jobs/{jobId}` 提供本人且仍具讀取權者的耐久進度，續作每批重驗 Maintain、權限版本與範圍。
撤權後不新增批次，保留已刪／其他流程已刪／剩餘計數與停止原因。
