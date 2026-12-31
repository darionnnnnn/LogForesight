# LogForesight

**事件日誌預警系統**：每天分析 Windows Server 的 Event Log 與 Linux 主機的 syslog，
在磁碟壞軌、服務反覆崩潰、暴力破解、帳號提權這類問題擴大之前**提早示警**，
並把要處理的問題派給負責的人、追到結案。

- **判定不靠 AI**：風險等級完全由確定性的規則、趨勢、慢速趨勢與關聯層決定；AI 服務掛掉，偵測和告警照常運作。
- **AI 只負責翻成白話**：地端小模型（llama.cpp／KoboldCpp，Gemma 27B 級）把結論寫成不懂 Event Log 的人也看得懂的摘要與處置建議。
- **看得出沒查到的地方**：主機沒回報、規則版本落後、取樣不足都會在畫面上標出來，不把「沒告警」當成「沒問題」。
- **規模**：設計目標是 3,000 台主機、15,000 個 PRTG 感測器、180 天歷史；SQLite 或 SQL Server 二選一。

唯一的執行與查詢介面是 `LogForesight.Web`（ASP.NET Core MVC，.NET 10），排程、分析、查詢、派工都在同一個站台裡。

## 畫面

> 以下截圖使用測試產生的模擬資料，主機名稱與事件皆為虛構。

### 總覽儀表板

一進站就看到需要你處理的事、各風險等級的主機日數、待派工問題與權限異動，每張卡都能點進明細。

![總覽儀表板](docs/images/dashboard.png)

### 風險日詳情

單一主機某一天的完整判讀：AI 白話摘要與建議處置放最上面，下面依類別列出重點問題、趨勢比對（前一日、歷史基準、近期出現天數）與原始訊息。

![風險日詳情](docs/images/risk-day.png)

### 問題查詢

跨主機、跨日期查問題。「依問題」視角把同一個問題在多台主機上的發生合併成一列，展開就看到受影響的主機與處理進度，可以直接交辦。

![問題查詢](docs/images/records.png)

### 主機詳情

單台主機的基本資料、所屬群組與負責人，以及這台目前所有交辦中的問題。

![主機詳情](docs/images/host.png)

### 交辦總覽

管理者看全部交辦單：上報逾期、派不出去、沒有收件人這類需要介入的事集中列在提醒區，下面是進行中、負載看板、待派與靜音中四個頁籤。

![交辦總覽](docs/images/work-orders.png)

### 報表

打開就是一句結論與三個數字（還沒結案、高風險、出現過風險的主機），接著是風險最多的主機、最需要注意的問題與每天的風險走勢；另有處理成效與問題類型兩個視角，可列印或投到大螢幕。

![報表](docs/images/reports.png)

## 主要功能

| 功能 | 說明 |
|---|---|
| 五層偵測 | 規則標記已知危險訊號 → 與歷史比對頻率（首次出現、頻率上升會升級嚴重度）→ 近 7 天與前 7 天的慢速趨勢 → 跨日誌的攻擊鏈／故障鏈關聯 → AI 白話翻譯。細節見 [DETECTION-SPEC](docs/DETECTION-SPEC.md) |
| Windows 與 Linux | Windows 讀 System／Application／Security 與 Defender、RDP Operational 頻道；Linux 經 NetIQ Sentinel 取 syslog，兩個平台各有一套規則。見 [LINUX-RULES](docs/LINUX-RULES.md) |
| NetIQ Sentinel 取數 | 多台 Sentinel 平行查詢、依網段掃描匯入主機、缺漏日自動回補。見 [NETIQ-API-REFERENCE](docs/NETIQ-API-REFERENCE.md) |
| PRTG 整合 | 鏡像 PRTG 裝置與感測器，把狀態變更與數值趨勢（磁碟、記憶體、CPU、Ping）當成跨來源佐證。見 [PRTG-SPEC](docs/PRTG-SPEC.md) |
| 交辦與自動派工 | 夜間依主機群組與處理能力自動派工、帶期限、逾期與上報提醒；處理人在「我的交辦」回覆，不需要處理的問題可以靜音 |
| 權限異動監控 | 直接比對本機 Administrators 成員與重要資料夾 ACL 的快照，不依賴稽核原則；每筆異動都要人工確認 |
| 規則維護 | 規則存在資料庫，在網頁上新增、停用、調整門檻，不必重新部署；儲存前自動檢查遮蔽與欄位合法性 |
| 告警抑制 | 依主機、主機群組或全站抑制已知雜訊；抑制只關掉通知，事件照常記錄 |
| 郵件通知 | 執行摘要、每日與每週彙總、高風險即時通知、管理者提醒；寄送失敗會自動補寄 |
| 授權 | 部門對應主機群組的群組制授權，支援 AD 登入；每位使用者只看得到自己範圍內的主機 |
| 操作說明書 | 站內附給非 IT 人員看的說明書 |
| 詢問 AI | 每頁右下角的對話視窗：問這一頁的資料（風險日詳情、交辦單、儀表板、報表、問題查詢）、問畫面怎麼操作、用一句話帶出查詢條件；只用本人看得到的資料，未設定 AI 時不出現 |

## 運作方式

```mermaid
flowchart LR
    subgraph SRC["資料來源"]
        WIN["Windows Event Log"]
        NETIQ["NetIQ Sentinel<br/>（Windows／Linux）"]
        PRTG["PRTG"]
    end
    subgraph DET["確定性偵測（AI 失效也照常運作）"]
        RULE["規則標記"]
        TREND["頻率趨勢"]
        SLOW["慢速趨勢"]
        CORR["關聯分析"]
    end
    RISK["風險等級判定"]
    AI["地端 AI<br/>白話摘要"]
    DB[("資料庫<br/>SQLite／SQL Server")]
    WEB["Web：儀表板、查詢、<br/>交辦、報表、通知"]

    SRC --> RULE --> TREND --> SLOW --> CORR --> RISK
    RISK -- 中風險以上才呼叫 --> AI --> DB
    RISK --> DB --> WEB
```

每次執行（排程或手動）的流程：

1. 檢查權限異動（每次執行都做，與歷史回補無關）。
2. 清除超過保留天數的紀錄，找出缺漏的日子：第一次執行回補近 120 天，平常檢查近 14 天。
3. 一次取回整個缺漏區間的事件，多個日誌來源平行掃描，按日分桶。
4. 由舊到新逐日分析：聚合統計 → 規則標記 → 頻率比對 → 慢速趨勢 → 關聯分析 → 判定風險等級。
5. 低風險日直接寫模板句；中風險以上把比對結果與近 14 天歷史交給 AI 寫白話摘要。
6. 寫回資料庫，更新儀表板，夜間派工並寄出通知。

已分析過的日期會跳過，重複執行不會產生重複紀錄。AI 呼叫失敗時該日維持「AI 待補」（`AiAnalyzed = false`），之後補上；規則與趨勢告警照常運作。

## 快速開始（開發環境）

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download)；跑前端行為測試另需 Node.js 22.7 以上。

```bash
git clone https://github.com/darionnnnnn/LogForesight.git
```

```bash
cd LogForesight && dotnet run --project LogForesight.Web --launch-profile http
```

1. 開啟 `http://localhost:5041`。
2. 以 `demo-admin` 登入（開發設定 `Auth:Provider=Stub`，不驗密碼）。
3. 照初始設定精靈確認儲存、認證、排程與外部取數設定。
4. 到「系統管理 > 主機」登錄主機，或在「NetIQ 維護」掃描網段匯入。
5. 到「排程作業」按「立即執行」跑第一次分析。

> `Stub` 驗證只在 `Development` 環境放行。正式環境要改用 AD 登入與環境變數，見下方「[部署](#部署)」。

跑測試：

```bash
dotnet test
```

## 專案結構

```
LogForesight.Core/     分析邏輯類別庫
├── Analysis/           規則表、趨勢比對、關聯分析、聚合統計、AI 呼叫
├── Models/             分析紀錄、AI 回應契約、使用者／主機／交辦等資料模型
├── Persistence/        SQLite／SQL Server 雙後端，StorageBackend 是唯一路由點
├── Configuration/      appsettings.json 對應的設定類別
└── Service/            AnalysisOrchestrator（分析主流程單一入口）、NetIQ 與 PRTG 管線、體檢
LogForesight.Web/      執行、查詢與維護介面（ASP.NET Core MVC）
├── Controllers/Api/    JSON API
├── Services/ Auth/ Repositories/
├── Views/Pages/        頁面殼（只回 View，資料由前端 fetch）
├── wwwroot/js/         原生 ES Modules：core/ 共用、pages/ 逐頁
└── HelpContent/        站內操作說明書
LogForesight.Tests/    xUnit 單元測試、前端行為測試與 UI 量測工具
docs/                  現行規格文件；docs/archive/ 是開發歷程
```

Core 的命名空間是 `LogForesight`（資料夾不對應命名空間）；Web 依 ASP.NET 慣例以資料夾對應 `LogForesight.Web.*`。

## 文件地圖

| 想知道 | 讀哪裡 |
|---|---|
| 偵測邏輯、危險訊號清單、趨勢與關聯規則、AI 策略、穩定性設計 | [docs/DETECTION-SPEC.md](docs/DETECTION-SPEC.md) |
| Web 頁面、API、授權、前端、設定、交辦與派工 | [docs/WEB-SPEC.md](docs/WEB-SPEC.md) |
| 規則機制（語意邊界、種子、匯入、資料庫映射） | [docs/RULES-SPEC.md](docs/RULES-SPEC.md)、[docs/LINUX-RULES.md](docs/LINUX-RULES.md) |
| 資料表、索引、保留與 Schema 升級 | [docs/DB-SPEC.md](docs/DB-SPEC.md) |
| NetIQ／Sentinel API | [docs/NETIQ-API-REFERENCE.md](docs/NETIQ-API-REFERENCE.md) |
| PRTG 整合 | [docs/PRTG-SPEC.md](docs/PRTG-SPEC.md) |
| 設計系統（色票、字型、元件） | [docs/DESIGN-SYSTEM.md](docs/DESIGN-SYSTEM.md) |
| 撰寫站內說明書 | [docs/HELP-WRITING-GUIDE.md](docs/HELP-WRITING-GUIDE.md) |
| 已知但刻意未做的項目 | [docs/BACKLOG.md](docs/BACKLOG.md) |
| 某個決策的來龍去脈 | [docs/archive/README.md](docs/archive/README.md) 索引（一般不需要打開） |

給 AI 代理的工作入口是 [CLAUDE.md](CLAUDE.md)。

---

以下是部署與維運手冊。

## 部署

**只需要部署 `LogForesight.Web` 一個執行檔**：排程、分析與查詢都在這個站台行程裡，沒有另外的批次程式。正式環境是 Windows。

### 以 Windows 服務執行

`Program.cs` 已加 `UseWindowsService()`：直接執行 `.exe` 或 `dotnet run` 不受影響，只有被服務控制管理器（SCM）啟動時才切換生命週期管理。

```
sc create LogForesightWeb ^
  binPath= "C:\path\to\LogForesight.Web.exe" ^
  start= auto
sc description LogForesightWeb "LogForesight 查詢介面（Web）"
sc failure LogForesightWeb reset= 86400 actions= restart/60000/restart/60000/restart/60000
sc start LogForesightWeb
```

- **服務帳號權限**：要能讀寫 `Storage:DataRoot`（含 SQLite 資料庫檔）與 `logs\` 目錄。
- **`sc failure` 是必要設定**：這套系統的用途是「沒人看的時候幫你看」，服務掛掉卻沒有自動重啟，監控本身就變成盲區。上面的設定是三次失敗各隔 60 秒重啟、失敗計數 24 小時歸零。
- **啟動逾時**：SCM 預設只等 30 秒。主機數多時首次啟動要做 schema 確認，超過 30 秒會被直接砍掉，症狀只是「服務起不來」，線索只在 `logs\`。遇到時調整登錄檔（毫秒，需重開機）：

```
reg add "HKLM\SYSTEM\CurrentControlSet\Control" /v ServicesPipeTimeout /t REG_DWORD /d 120000 /f
```

### Security log 讀取權限

讀不到 **Security log** 時該來源會略過並提示，System／Application 仍正常分析，但入侵偵測會大幅失效：暴力破解、帳號與權限異動、稽核清除、跨日入侵鏈等關聯模式都建立在 Security log 上。部署前務必確認執行帳號讀得到 Security log。

以 SYSTEM（上面的 `sc create` 沒有指定帳號時就是）或系統管理員帳號執行時，本來就讀得到。其他帳號做這三件事，不必改用系統管理員執行，也不必改登錄機碼的權限：

1. **把執行站台的帳號加入本機「Event Log Readers」群組**（用系統管理員身分開啟命令提示字元執行）：
   - Windows 服務：`net localgroup "Event Log Readers" "<網域或電腦名稱>\<帳號>" /add`
   - IIS，集區身分是預設的 ApplicationPoolIdentity：`net localgroup "Event Log Readers" "IIS AppPool\<集區名稱>" /add`，集區叫 `LogForesight` 就填 `IIS AppPool\LogForesight`。集區改用指定帳號時，加入的是那個帳號。
2. **重新啟動站台服務**（IIS 為應用程式集區）。沒有重新啟動，加了群組也不會生效；IIS 仍讀不到時再執行一次 `iisreset`（同一台 IIS 上的網站都會短暫中斷）。
3. **讓 Security log 保留至少兩天**：夜間分析的是昨天一整天。保留不到一天時，站台主機每天都標成「資料不完整」、不當趨勢基準，System 與 Application 的趨勢告警也會一起停。加大上限用 `wevtutil sl Security /ms:1073741824`（1 GB，單位是位元組）。

系統健康的提醒要等下次分析讀得到後才會消失；先前讀不到的日子不會自動補回來，要用「立即執行」重新分析。不分析站台自己這台時，到「系統 > 排程作業」的「排程設定」頁籤關掉「分析本機主機」，提醒就會消失。

### HTTPS（Kestrel）

正式環境不要用 `dotnet dev-certs` 的開發憑證。在 `appsettings.json` 加 `Kestrel` 區段綁正式憑證：

```json
{
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:8443",
        "Certificate": {
          "Path": "C:\\certs\\logforesight.pfx",
          "Password": ""
        }
      }
    }
  }
}
```

- `Certificate:Password` 不要寫進版控，用環境變數 `Kestrel__Endpoints__Https__Certificate__Password` 覆寫。
- 憑證更新是手動流程：換 pfx、更新路徑與密碼、重啟服務。到期前要排進 runbook 提醒。

### 環境變數（不進版控的機密）

`appsettings.json` 會進版控，下列欄位在正式環境**一律**用環境變數覆寫（設定檔留空）：

| 環境變數 | 對應設定 | 用途 |
|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | — | 正式站台設為 `Production`（未設定時預設就是 Production）。`WebAppSettings.Validate()` 的啟動檢查（Stub 驗證、已知測試雜湊黑名單）只有 `Development` 放行 |
| `Auth__ServerAdmin__PasswordHash` | `Auth:ServerAdmin:PasswordHash` | 本地救援帳號密碼雜湊，以 `LogForesight.Web.exe --hash-password` 產生。設定檔內建值是已知測試值，會被擋下 |
| `LF_CRYPTO_KEY` | — | 密碼欄位（Sentinel、PRTG、SMTP、AI API 金鑰）的加密金鑰（base64，解碼後恰為 32 bytes）。**選填**：未設定時首次啟動自動產生金鑰檔，見下節 |
| `Storage__ConnectionString` | `Storage:ConnectionString` | `Storage:Type=SqlServer` 時的連線字串 |
| `Kestrel__Endpoints__Https__Certificate__Password` | `Kestrel:Endpoints:Https:Certificate:Password` | HTTPS 憑證密碼 |

### 密碼欄位的金鑰檔

沒有設定 `LF_CRYPTO_KEY` 時，站台首次啟動會在 `Storage:DataRoot\keys\lf-crypto.key` 產生站台專屬金鑰，並把資料庫中舊格式的密碼欄位重新加密。啟動 log 會印出「密文金鑰來源」。

- **金鑰檔要另外備份，不要和資料庫放在一起**：只拿到資料庫備份的人解不開密碼，這正是它的用途。
- **搬到新主機時資料庫與金鑰檔要一起搬**：只搬資料庫，設定頁與「系統健康」會顯示「金鑰檔與資料庫不相符」。解法是還原正確的金鑰檔，或在設定頁重新輸入**全部**憑證（PRTG、SMTP、AI 與每一台 Sentinel 的密碼，**含已停用的 Sentinel**；用不到的 Sentinel 可以刪除，SMTP、AI 可以勾選清除）後重啟。啟動時每一筆密文都解得開，才會把資料庫記錄的金鑰指紋更新為目前金鑰檔；只要還有一筆解不開，警示就會留著。PRTG 目前認證方式以外的舊密文不算，切回該方式時才要重新輸入。
- **`DataRoot` 放在部署目錄之外，或把 `keys\` 排除在清除範圍**：重新部署若清空整個目錄，金鑰檔會一起消失，下次啟動又產生新金鑰，所有憑證都解不開（log 會寫「金鑰檔遺失」）。IIS「先清空再複製」的部署流程，排除清單要同時含 `keys\` 與 `dataprotection\`。
- **共用同一個資料庫的多個站台必須共用同一把金鑰**（同一份金鑰檔或同一個 `LF_CRYPTO_KEY`），否則會互相判定不相符。
- **權限**：金鑰檔的存取權限限縮為「建立它的帳號＋Administrators」。請讓站台第一次啟動就用正式的執行帳號；若先用管理員手動啟動過，之後服務會讀不到金鑰檔而無法啟動，要在該檔「內容 › 安全性」加入執行帳號的讀取權限。
- **降版**：密文是新格式，舊版程式解不開；降版後要在設定頁重新輸入各密碼欄位。升級前先備份資料庫。
- PRTG 維護頁的資料搬運（匯出／匯入）不含任何密碼欄位，不受金鑰影響。

### 登入 cookie 與 Data Protection 金鑰環

登入 cookie 是 ASP.NET Core Cookie Authentication 的加密票證，由 Data Protection 加密簽章；PRTG 的分頁游標也用同一個金鑰環。

- 金鑰環存在 `Storage:DataRoot\dataprotection\`，應用名稱固定為 `LogForesight`，不隨部署路徑變動。
- 啟動時建立並限縮權限：Unix 目錄 700、檔案 600；Windows 移除繼承，只留執行帳號與 SYSTEM。建不起來會中止啟動。
- **既有目錄屬於別的帳號時啟動會失敗**（例如先用管理員手動跑過）：錯誤訊息會帶目錄路徑與目前的執行身分。刪除該目錄或重設權限後重啟即可。
- **遺失只會讓全員重新登入、舊分頁游標失效，不影響資料，不必備份**。整份資料目錄備份時建議排除 `dataprotection\`：備份副本流出時，持有者可據以偽造登入 cookie。
- 多個站台實例各自有各自的 `DataRoot`，登入 cookie 不互通。
- Cookie 的 `Secure` 旗標跟隨請求：HTTPS（或反向代理帶 `X-Forwarded-Proto: https`）才附上。Path 跟著站台掛載路徑，同一台主機掛正式與測試兩個 Application 時登入身分不會互相覆蓋。

### 登入不了時的診斷順序

「帳號密碼確定正確卻登不進去」有好幾種成因，照這個順序查最快：

1. **畫面顯示「頁面資源載入失敗…」且登入鈕被停用**：登入頁的 JS module 沒載入成功。開 F12 Console 看是哪一支 `js/` 檔 404 或 MIME 錯誤（子 Application 部署下多半是靜態檔路徑或瀏覽器快取住舊檔）。
2. **F12 > Network 有沒有發出 `POST api/auth/login`**：沒有＝同上；回 401＝帳號或密碼問題（第 4 步）；回 200 卻仍被打回登入頁＝第 3 步。
3. **Cookie 沒被瀏覽器接受**：檢查回應的 `Set-Cookie lf_session` 有沒有出現、旗標是否合理。請求若帶著舊的 `lf_auth` cookie，站台會在回應清掉它；`Set-Cookie` 正常送出而瀏覽器仍不帶回，才需要清一次瀏覽器 cookie。剛重新部署或資料目錄被清空後全員被登出一次屬預期。
4. **看 `logs/web.log`**：serverAdmin 的登入成功、密碼錯誤、鎖定都會留紀錄；站台「稽核紀錄」頁的 `login`／`login_failed` 是另一條獨立紀錄。兩邊都沒有紀錄＝請求沒到後端，回到第 1 步。
5. **設定被覆寫**：環境變數 `Auth__ServerAdmin__PasswordHash` 的優先權**高於** `appsettings.json`。另確認 `ASPNETCORE_ENVIRONMENT` 不是 `Development`，否則 `appsettings.Development.json` 會蓋掉設定。
6. **AD 未設定時一般帳號一律登入失敗**，訊息與密碼打錯相同（刻意不洩漏帳號是否存在）。此時只有 serverAdmin 進得來；「系統管理 > 設定」的 AD 區塊會顯示是否生效。

> `PasswordHash` 誤填**明文密碼**時，站台會在啟動時中止並指引改用 `--hash-password` 產生雜湊。

### 以 IIS 子 Application 部署

站台可以掛在 IIS 網站底下的 Application，網址帶前綴（`http://host/LogForesight/...`）：

1. **安裝 ASP.NET Core 10 Hosting Bundle**，裝完執行 `iisreset`。沒裝就部署會看到「HTTP Error 500.31 - Failed to load ASP.NET Core runtime」。主機不能安裝執行階段時，改用自帶執行階段的發行方式：`dotnet publish LogForesight.Web -c Release -r win-x64 --self-contained true`（IIS 仍需 ASP.NET Core Module）。.NET 8 與 .NET 10 的 Hosting Bundle 可以並存。
2. **`dotnet publish -c Release`**：輸出會自動含 `web.config`。版本識別（commit）依序取自建置參數 `-p:SourceRevisionId=<commit>`、匯出的壓縮檔（`git archive` 或 GitHub 的「Download ZIP」）、git 工作目錄，後兩種會自動帶。三種都沒有時（例如不含 `.git` 的資料夾複本），Release 發行會失敗；加上參數就能發行，例如 `dotnet publish LogForesight.Web -c Release -p:SourceRevisionId=<commit>`，`<commit>` 到這份原始碼原本的 git 工作目錄執行 `git rev-parse --short HEAD` 取得。確定要在沒有版本識別的情況下發行，加 `-p:AllowUnknownRevision=true`。部署後到「系統 > 系統健康」核對版本（顯示「建置時未取得版本識別」就分不出部署了哪一版）。
3. **IIS 管理員**：在網站底下「新增應用程式」，別名填 `LogForesight`、實體路徑指向發行目錄。
4. **應用程式集區**設為「無受控程式碼」，身分要能讀寫 `Storage:DataRoot`（含 `keys\`）與 `logs\`。要分析這台主機的 Security log，另外把 `IIS AppPool\<集區名稱>` 加入「Event Log Readers」群組，見「[Security log 讀取權限](#security-log-讀取權限)」。
5. **應用程式集區必須常駐**：排程、AI 分析、PRTG 快照都跑在站台行程裡，IIS 預設閒置 20 分鐘就回收，夜間沒人開頁面時排程窗口會整段錯過。
   - 應用程式集區「進階設定」：**啟動模式＝AlwaysRunning**、**閒置逾時（分鐘）＝0**、**定期回收的固定時間間隔＝0**（需要回收時改設白天的特定時間）。
   - 應用程式「進階設定」：**預先載入已啟用＝True**（需安裝「應用程式初始化」IIS 功能）。
   - 仍有漏跑時（停機、手動回收），「錯過窗口時自動補跑」（預設開）會在窗口結束後 4 小時內補跑一次；超過 4 小時不自動補，系統健康與全站告示會提示資料過期。
   - **確認常駐設定有生效**：部署隔天到「系統 > 系統健康 > 站台連續性」看「行程啟動時刻」與停機時段。夜間沒人操作卻出現停機時段、或啟動時刻每天都在變，代表應用程式集區仍會被回收或主機會睡眠。
   - **停機警示**：近 24 小時停機合計達 30 分鐘時，系統健康列出「站台近 24 小時停止執行合計 N 分鐘」，24 小時後自然消失。停機期間的 PRTG 資料不需要手動補：恢復後第一次取數會接續補齊狀態變更、停跑的日子自動補評估（最近 7 天內），數值缺口由補抓服務慢慢補回；停機超過 30 天時狀態紀錄自恢復當天重新起算。快照取樣在停機的小時算成「站台未執行」，累計 6 小時就在 PRTG 快照卡警示取樣不足。主機名稱或時區與上次不同時記一筆環境變更，搬移期間的空白不算停機。
6. **記憶體**：.NET 堆上限是實體記憶體的 60%（`System.GC.HeapHardLimitPercent`）。懷疑記憶體異常時先看「系統 > 系統健康 > 記憶體」卡與排程作業的「匯出分析資料」（每趟的開始／結束記憶體在 `runMemory`）。要區分「真的沒釋放」與「GC 不急著還記憶體」，可暫時設應用程式集區環境變數 `DOTNET_gcServer=0` 改用 Workstation GC 跑一晚比對，或用 `dotnet-gcdump collect -p <PID>` 取堆快照。調整上限的方式見「[升級注意事項](#升級注意事項)」。

**不需要設定 `Server:PathBase`**：in-process 託管時掛載路徑自動辨識，前端也會跟著補前綴（WEB-SPEC §8.1a）。

### 防火牆

內網管理系統用 Kestrel 直曝＋防火牆限縮來源即可：只開放站台埠號（如 8443）給實際會用到的內網範圍，不對外網開放。組織要用既有 IIS 統一入口時，改用上面的 IIS 子 Application 部署。

### 目錄配置

```
D:\LogForesight\
└─ Web\                    ← LogForesight.Web.exe 與 appsettings.json
    ├─ Db\                  ← SQLite 檔 logforesight.db（Storage:DataRoot 底下）
    ├─ keys\                ← 密碼欄位金鑰檔（必須備份）
    ├─ dataprotection\      ← 登入 cookie 金鑰環（不必備份）
    └─ logs\                ← 診斷檔案 log
```

`Storage:DataRoot` 留空時等於執行檔目錄。

SQLite 使用 WAL 日誌模式（`Storage:SqliteWal`，預設 true），資料庫目錄會多出 `logforesight.db-wal`、`logforesight.db-shm`。**備份時三個檔一起備份**（或先停站再備份），只複製 `.db` 會遺失最近尚未寫回主檔的交易。

## 設定檔（appsettings.json／nlog.config）

`appsettings.json` 放在執行檔目錄。找不到時使用預設值；**存在但格式錯誤時直接中止啟動**並印出錯誤位置，避免靜默改用預設值而把資料寫進錯誤的儲存後端。

這個檔只保留「站台還沒起來、資料庫還沒連上之前就必須知道」的啟動與安全前提：

```json
{
  "Server": { "PathBase": "" },
  "Storage": { "Type": "Sqlite", "DataRoot": "", "ConnectionString": "" },
  "Jwt": { "ExpireHours": 8, "CookieName": "lf_session" },
  "Auth": {
    "Provider": "Stub",
    "ServerAdmin": { "Account": "svc-lfadmin", "PasswordHash": "<測試值>" }
  },
  "AllowedHosts": "*"
}
```

| 設定 | 預設值 | 說明 |
|---|---|---|
| `Server.PathBase` | `""`（掛在網站根目錄） | 站台掛載前綴（例 `/LogForesight`）。**IIS 子 Application 不需要設定**；只有「Kestrel 直曝＋反向代理加了前綴」才填，值必須以 `/` 開頭 |
| `Storage.Type` | `Sqlite` | `Sqlite`（測試／開發，單一 `.db` 檔）或 `SqlServer`（正式環境，2,000 台以上量級）。詳見 WEB-SPEC §10.5 |
| `Storage.DataRoot` | `""`（執行檔目錄） | 資料根目錄，決定 SQLite 檔、金鑰與診斷 log 的位置 |
| `Storage.ConnectionString` | `""` | `Type=SqlServer` 時的連線字串，正式環境以環境變數覆寫。`Type=Sqlite` 留空＝`{DataRoot}\Db\logforesight.db`；未明寫 `Pooling` 時自動補 `Pooling=False`（Microsoft.Data.Sqlite 連線池與 EF user function 併發時會出錯） |
| `Jwt.ExpireHours` | `8` | 登入閒置時限（小時，大於 24 以 24 計並記警告）：有操作就延長，閒置超過就登出；連續登入另有 24 小時絕對上限。區段名稱沿用 `Jwt`，登入 cookie 沒有簽章金鑰設定 |
| `Jwt.CookieName` | `lf_session` | 登入 cookie 名稱 |
| `Auth.Provider` | `Stub` | `Ad`（正式；AD 伺服器在「系統管理 > 設定」設定）或 `Stub`（測試，不驗密碼；Production 啟動會被擋下） |
| `Auth.ServerAdmin` | `svc-lfadmin` | 本地救援帳號（指派 admin 成員、AD 停擺時的入口）。連續失敗由登入節流處理。`PasswordHash` 以 `--hash-password` 產生，正式環境以環境變數覆寫 |

**其餘可調整項都在「系統管理 > 設定」（資料庫），改完即時生效、不必重啟**：AI 位址、金鑰與進階參數、權限監控資料夾、分析參數、CSV 匯入上限、各項保留天數、AD 驗證伺服器、郵件通知、派工、資源守門與系統健康。NetIQ 連線與節流在「NetIQ 維護」頁，PRTG 在「PRTG 維護」頁。完整清單見 WEB-SPEC §12。

首次啟用或升級時需要注意的設定：

| 設定或頁面 | 預設值 | 手動動作 |
|---|---|---|
| PRTG 擷取（`PrtgEnabled`／取數範圍） | 關閉 | 要使用 PRTG 時到「PRTG 維護 > 擷取參數」設定連線、選取範圍並儲存 |
| `PrtgFetchStrategy` | `conservative` | 不需要；要對觸發主機逐顆補歷史值時另選激進策略或啟動回填 |
| `PrtgResourceGuardEnabled` | `false` | 不需要；啟用前先在「資源守門」預覽 sensor 與當下值 |
| `PrtgResourceGuardCpuPercent`／`MemoryFreePercent` | `85`／`10` | 不需要；現場應核對 sensor 語意與門檻方向 |
| `PrtgResourceGuardCheckSeconds`／`PauseMinutes`／`Strikes`／`MaxPauseMinutes` | `60`／`5`／`2`／`120` | 不需要 |
| 排程錯過窗口補跑 | 開啟，結束後 4 小時內一次 | IIS 或服務曾停機時，先查「系統健康」與「排程作業」再決定是否手動執行 |
| `Storage:SqliteWal` | `true`（僅 SQLite） | 備份時包含 `.db`、`-wal`、`-shm`；需要回退時設為 `false` 並重啟 |
| `Storage:SqliteCacheSizeKb`／`SqliteMmapSizeBytes`／`SqliteSoftHeapLimitBytes` | `65536`（每條連線 page cache 64 MB）／`1073741824`（1 GB 記憶體對映）／不設軟上限（僅 SQLite） | 不需要；「系統健康 > 記憶體」卡的 SQLite 堆峰值偏高時再調小。可用應用程式集區環境變數 `Storage__SqliteCacheSizeKb` 等覆寫；改完重啟，軟上限改回不設也要重啟才解除。SqlServer 後端填了會記警示並忽略 |
| `Server:TrustedProxies` | 空清單 | 使用反向代理且要按來源 IP 節流登入時，填入可信代理的 IP |
| `Server:FrameOptions`／`Server:Csp` | `DENY`／依環境決定 | 被其他入口網站以 iframe 嵌入時改 `FrameOptions`；CSP 可設 `Off`、`ReportOnly`、`Enforce` |
| Data Protection 金鑰環 `dataprotection\` | 首次啟動自動建立 | 不必備份，備份資料目錄時建議排除 |
| 加密金鑰檔 `keys\lf-crypto.key` | 首次啟動自動產生（使用 `LF_CRYPTO_KEY` 時不產生） | 必須備份；搬遷時與資料庫一起還原並確認執行帳號 ACL |
| 處理說明常用語 | 全站預設（出廠為空） | 管理者可在設定頁填全站預設；個人可自行儲存 |
| 排程新鮮度確認期限 | 未確認 | 過期告示需管理者在「系統 > 系統健康」確認並設定靜音期限 |

設定鍵的完整欄位、限制與安全欄杆以 [PRTG-SPEC](docs/PRTG-SPEC.md) §7、[WEB-SPEC](docs/WEB-SPEC.md) §9.9b 為準。

`nlog.config` 控制診斷檔案 log 的等級與輪替，見「[診斷用檔案 Log](#診斷用檔案-lognlog)」。

## 升級注意事項

**升級前先做兩件事：備份資料庫（SQLite 連同 `-wal`、`-shm`），並到「系統管理 > 設定」確認各項資料保留天數。**

### 升級後要做的操作

- **到「PRTG 維護 > 鏡像狀態」執行一次「同步結構與對應」**：PRTG 鏡像原本只有夜間排程會更新，主機對應、資源守門的自動偵測、觸發式取數都建立在它之上；不先同步就要等到隔天才對得上。
- **到「規則維護」套用內建規則更新**：頁頂會出現升級橫幅（目前內建規則版本 v15，含稽核記錄清除 1102 的 `Eventlog` 來源規則與記憶體、CPU、Ping 趨勢規則）。手動改過的內建規則要勾選「覆蓋已修改的內建規則」才會更新。
- **確認 AI 是否要啟用**：AI 服務只要設定好就一律啟用，排程作業頁的「啟用 AI 分析排程」勾選已移除。原本刻意關著的站台升級後 AI 會開始運作，不希望如此請到「系統管理 > 設定 > AI 服務」清空設定。存量校正回填未完成前不會搶跑。
- **SQLite 資料庫位置**：舊版把 `logforesight.db` 放在 `Storage:DataRoot` 直下，現在預設落點是底下的 `Db\`。站台會在新位置建立空資料庫、舊檔留在原地；要沿用既有資料，請在啟動前把 `logforesight.db`（連同 `-wal`／`-shm`）搬進 `Db\`，或在 `Storage:ConnectionString` 明寫舊路徑。
- **站台主機讀不到 Security 記錄檔時，把執行站台的帳號加入本機「Event Log Readers」群組，再重新啟動站台服務**：讀不到的站台，登入與權限類事件不會分析，系統健康會列為原因，執行總表那幾天是「有警告」。已經加過的站台不必再做，但先確認 Security 記錄檔能保留兩天以上，太小就加大。
  指令、IIS 要加入哪個帳號、提醒什麼時候消失、不分析站台主機時怎麼關，見「[Security log 讀取權限](#security-log-讀取權限)」。
- **部署完成後**：到「系統健康」確認新鮮度；到「稽核紀錄」查詢時指定起日，避免把預設範圍外的舊紀錄誤當成不存在。

### 登入與帳號

- **登入改用 ASP.NET Core 內建 Cookie Authentication，升級後所有人會被登出一次**。舊的登入 cookie（`lf_auth`）不再被讀取，下一次請求時會被清掉。
- **回滾到舊版的前提**：舊版需要 `Jwt:SecretKey`（環境變數 `Jwt__SecretKey` 或設定檔），該設定仍在才能回滾；回滾後全員重新登入一次。使用者資料多出的 `SessionVersion` 欄位舊版會忽略。
- `Jwt:SecretKey`、`Jwt:Issuer`、`Jwt:Audience` 已不使用。環境變數 `Jwt__SecretKey` 請保留到確認不會再回滾後再刪除（留著不影響啟動）。
- `Jwt:ExpireHours`（預設 8 小時）改為閒置時限，連續登入另有 24 小時絕對上限。登出與停用帳號即時生效，登出後該帳號所有裝置上的登入一併失效。
- 新增資料夾 `{Storage:DataRoot}\dataprotection\`（見「[登入 cookie 與 Data Protection 金鑰環](#登入-cookie-與-data-protection-金鑰環)」）。重新部署若清空整個資料目錄，會出現同樣的一次性登出。
- **登入帳號的網域前綴**：登入時帳號會先去掉 `網域\` 前綴再比對（`CORP\bob` 與 `bob` 視為同一人，登入失敗次數也合併計算），找不到才用原字串比對。升級前請查 `lf_users` 的 `account`：若同時存在 `CORP\bob` 與 `bob`，升級後以 `CORP\bob` 登入會對到 `bob`。
- **權限收緊**：PRTG 搬運、PRTG 成效與校準匯出端點需要「檢視全部」能力（ViewAll）；權限異動查詢 API 需要確認權限異動能力（ConfirmPermission）。有人反映頁面打不開時先確認其角色能力。
- 「立即派工」需要指派能力（系統管理員），救援帳號不能使用。
- **「詢問 AI」對所有登入者開放**：AI 設定好之後，每頁右下角都會出現對話視窗，問得到的內容依各人權限。使用的人會變多，模型主機忙不過來時，到「系統健康」看「詢問 AI」的排隊與失敗次數。

### 安全標頭與 CSP

- **所有回應多了三個安全標頭**：`X-Content-Type-Options`、`Referrer-Policy`、`X-Frame-Options: DENY`。若有其他入口網站以 iframe 嵌入本站，把 `Server:FrameOptions` 改為 `SAMEORIGIN` 或空字串。
- **內容安全政策（CSP）預設強制**：所有回應帶 `Content-Security-Policy`（Development 環境預設只回報）。`Server:Csp` 可設 `Off`、`ReportOnly`、`Enforce`，留空＝依環境決定。違規回報寫入 `web.log`（logger `LogForesight.Web.CspReport`，同一違規 60 秒只記一次）。反向代理若自行加了 CSP，瀏覽器會取兩者的交集。未設 `Server:TrustedProxies` 時，回報端點的每 IP 節流會讓代理後的所有使用者共用一個額度。
- **升級後若有頁面功能失效**：先把 `Server:Csp` 設成 `ReportOnly` 重啟恢復使用，再到 `web.log` 查 `LogForesight.Web.CspReport` 找出被擋的資源。
- **`Server:PathBase` 格式錯誤時啟動訊息會點名設定鍵**（值必須以 `/` 開頭）。掛在 IIS 子 Application 底下時不要再設 `Server:PathBase`，重複設定會變成雙重前綴（啟動時記警告）。
- **IP 位址只認完整四段寫法**：`10.1`、`12345`、`0x7f.1` 這類簡寫不再被當成 IP（以前會被解成別台主機的位址）。影響三處：(1) PRTG 裝置位址欄是簡寫的改走主機名稱比對，升級後跑一次「同步結構與對應」看衝突清單；(2) NetIQ 主機清單的十六進位寫法會被判為格式錯誤，請改成一般四段寫法；(3) 權限異動以主機名稱判斷 IP 時，純數字名稱不再被當成 IP。

### 記憶體與字級

- **站台記憶體設硬上限**：`runtimeconfig.template.json` 的 GC 設定修正為 runtime 認得的鍵名（`System.GC.ConserveMemory`，原先的鍵沒有生效），並加上 `System.GC.HeapHardLimitPercent=60`。達到上限時那一趟排程會中止，執行紀錄與排程狀態卡顯示「記憶體上限」，站台本身繼續服務；記憶體卡用到 85% 時健康狀態轉黃。
  - 上限只管 .NET 堆，SQLite 等原生記憶體不受約束。記憶體卡與執行紀錄裡的「峰值」是行程啟動以來的最高值，站台重啟後會掉回基線。
  - 要調整時設**機器層環境變數**或 IIS **應用程式集區環境變數** `DOTNET_GCHeapHardLimitPercent`（十六進位，例如 `0x46`＝70%），不要改發行目錄內的 `*.runtimeconfig.json`（「先清空再複製」的部署流程會把它洗掉）。改完重啟，到記憶體卡或 `web.log` 啟動那一行「GC 設定生效值」確認。
- **全站字級調整為業界標準大小**：字級由瀏覽器的預設字級與右上角「小／中／大／特大／最大」決定，不再隨螢幕寬度放大。預設「中」的內文是 16px（FHD 螢幕上比舊版小一些），想維持原本大小請改選「大」。已存的選擇會沿用。

### 資料保留與儲存

- **保留鍵合併**：「詳情保留天數」與「風險 log 暫存保留天數」合併為「原始事件內容保留天數」（`RawEventRetentionDays`）。升級時自動取兩舊值中**較小者**；想要較大值的話升級後到設定頁改回來。
- **資料清理第一次對 NetIQ 主機生效**：舊版的清理實際上只作用於本機主機，透過 NetIQ 收錄的主機從來沒被清過。升級後第一晚起，超過保留天數的 NetIQ 主機紀錄會真的被刪除。若當初把天數設得很短，升級前務必改成真正要的值。積壓量大時分多次清完（單次上限 50,000 筆），執行畫面會申報剩餘筆數。
- **保留天數的下限是 90 天**（四個保留期設定與首次回補天數皆同）。已儲存的值不會被改動，下次按儲存時才會要求補到 90 以上。
- **告警抑制的到期日寫成最後一個有效的日子**：規則頁、體檢報告與執行輸出的日期會比升級前早一天，實際停止抑制的時間沒有變，資料也不必改。
- **PRTG 簡化（不可逆刪除）**：升級時會刪除已移除機制留下的設定資料（可信取樣、資格、容量准入、資源壓力等 blob，清單見 [DB-SPEC](docs/DB-SPEC.md)「PRTG 相關儲存」），**請先備份**。
- **權限異動的原始訊息全文**（`raw_text`）只對升級後新寫入的資料生效；既有列只存了前 500 字，不會回填，展開明細時畫面會標註。
- **權限異動的資料維護（自動、各跑一次）**：站台啟動時會重剖既有 NetIQ 權限異動列以補上物件類型與處理程序名稱（EventId 4670 的非檔案物件改分到「物件權限變更」），並刪除沒有明細的舊「權限異動（彙總）」總計列。
- **log 改為每日歸檔**：當天是 `logs\web.log`，歸檔在 `archive\web-yyyy-MM-dd.log`，另有 `error.log` 分流 Warn 以上。

### 判定與通知行為

- **低風險日不再呼叫 AI**：規則判定為低風險、且沒有 AI 拉高紀錄的主機日直接略過 AI，待補件數會明顯下降；「AI 呼叫數」只計實際呼叫過 AI 的日子。
- **Low 嚴重度簽章的「頻率上升」不產生告警文字**：只有 Medium 以上嚴重度的簽章才會因頻率上升產生告警並參與風險判定；趨勢判定本身不受影響（`Trend` 仍標 `Rising`）。細節見 DETECTION-SPEC「Low 簽章的趨勢出口」。
- **Linux 破解得手判定加上時序**：SSH 失敗之後才有成功登入才算得手。重跑既有 Linux 主機日時，先前判為高風險的日子可能降級，屬判定更準確。
- **關聯告警收窄**：關聯層只採計達門檻的規則簽章；【滅跡】只以 1102／4719 為錨點，且其他安全事件須高於低嚴重度；【時間偏移→驗證失敗】只認時間服務事件 29／36／47／50。關聯告警數可能下降。
- **NetIQ 只查合法 IPv4 與已知作業系統的主機**：位址不是 IPv4 或作業系統不是 Windows／Linux 的主機，每次執行逐台警告並略過，不再整批被 Sentinel 拒絕。
- **外部服務逾時顯示為失敗**：Sentinel、AI 等外部服務逾時，執行紀錄顯示「失敗：呼叫外部服務逾時」，不再顯示成「已停止（使用者取消）」；NetIQ 單批逾時只讓該批記為失敗，下次執行自動補跑。
- **報表問題總數排除靜音問題**，數字可能比升級前小。
- **報表的主機數不重複計算已併入別台的主機**，選「未結案」「未處理」「未指派」時台數可能比升級前小。執行總表的「未執行」不計新主機加入前的日子。
- **AI 文字的改正只對新產生的內容有效**：LaTeX 符號轉成一般字元、正確的繁體詞不再被改掉（例如「項目的權限」不會再變成「專案的許可權」），升級前已存的摘要與判讀不會回頭改。
- **交辦**：管理者代為結案選「不處理／誤報／已知雜訊」時，要勾選「之後不再自動派工」才會停派；處理人自己回覆這三種狀態仍然停派，可在「交辦總覽 > 待派」下方的「不再自動派工」區恢復。升級前以這三種狀態結案的舊案件視同停派。
- **管理者提醒信**：已啟用郵件與交辦單通知的站台，升級後第一夜起 admin 群組會收到「管理者提醒」（上報超過 N 天沒人處理、派不出去的問題、上報時沒有收件人的單），內容含升級前累積的項目。間隔在「設定 > 郵件通知」的「管理者提醒間隔（天）」，填 0 不寄信。
- **信件連結**：要附連結需到「設定 > 郵件通知」填「站台網址」。
- **郵件通知可能補寄一次**：「已寄出」收據的保留期縮短為實際回看所需的天數，SMTP 連線被拒、DNS 或 TLS 失敗這類確定沒寄出的情況改為可重寄；先前因此卡住的內容可能補寄一次。
- **系統健康的整體狀態納入更多條件**（保留清除失敗、排程過期、PRTG 同步警告等），維護人員與開發人員進任何頁面時導覽上方會列出原因；升級後出現「需要注意」屬預期。

### PRTG

- **三條資源壓力規則已移除**，改用記憶體、CPU、Ping 趨勢規則（與既有磁碟趨勢共四條，預設停用，門檻暫定），最早要累積 28 個有效日才可能命中。
- **PRTG 問題不再觸發即時告警信**，改在每日／每週摘要的 PRTG 段呈現。
- **預設 sensor type 白名單**加入 Ping、移除兩種 Traffic；已儲存的白名單不會被改寫。
- **數值時間以 PRTG 回傳的 UTC 為準**：請把 PRTG 帳號時區設成與服務主機相同，不同時執行輸出會有警告。
- **只有 PRTG 問題的主機日**：當天沒有日誌分析紀錄但有 PRTG 問題的主機，會建立只有 PRTG 的主機日；它不算「已分析」，不影響缺日補跑。
- **資源守門**：設定在「系統管理 > 設定 > 資源守門」頁籤（同時節制 NetIQ 取數與 PRTG 擷取），受監看清單留空時夜間自動偵測並填入。
- **裝置位址比對放寬**：位址欄填「IP 加通訊埠」或 DNS 名稱都能對應到主機清單的 IP，升級後第一次對應可能多對上一批主機。
- **人工對應的裝置已不在 PRTG 時不再取數**：維護頁該列標示「PRTG 已無此裝置」，可直接移除該筆對應。
- **結構同步回傳 0 台裝置時判為失敗**：看到「PRTG 回傳 0 台裝置，請檢查 PRTG 帳號權限與取數設定」時，請確認帳號權限與取數範圍。存規則不再中止進行中的結構同步、回填與快照。
- **範圍與清理的安全欄杆**：結構同步與主機對應全部成功、監看裝置範圍非空且完整、裝置鏡像本趟成功更新、通過縮小保護時，會立即清除取數範圍外的 `lf_prtg_values` 與 `lf_prtg_state_changes`。其餘情況（範圍計算失敗、空結果、部分處理、首次沒有基準、監看裝置數驟減）不自動清除，到「監看範圍外資料」先預覽再按「確認清除」。資源守門使用的裝置與 sensor 會保留。
- **操作入口**：`/runs` 的 PRTG 卡只顯示狀態；啟動「同步結構與對應」或「歷史回填」請到「系統管理 > PRTG 維護」。排程作業頁的「立即執行」勾選「一併補齊 PRTG 數值」才會依該次要求補值。
- 移除的設定鍵與頁籤（Trusted profile、狀態涵蓋進度、資格文件與時間基準、正式判定試點、驗收證據包等）的現況見 [PRTG-SPEC](docs/PRTG-SPEC.md)。

### API 與維運

- **API 錯誤碼調整**：登入帳密錯誤回 `auth_failed`、太頻繁回 `rate_limited`（429，帶 `Retry-After`）、升級遷移中回 `service_unavailable`（503）、外部服務逾時回 `upstream_timeout`（503）、用戶端中斷回 499。外部監控若依錯誤碼字串告警請一併調整。AI 功能另有每人每分鐘上限。
- **補跑預覽遇到 NetIQ 執行狀態帳本不完整時回 HTTP 409**（`netiq_attempt_ledger_invalid`）；自行呼叫 `/api/admin/schedule/run-preview` 的外部腳本若以 HTTP 200 判斷成功，需改看狀態碼。
- **日誌 logger 名稱變更**：`SettingsController` 拆成 `SettingsController`、`PrtgBackfillAdminController`、`PrtgScopeEstimateController`、`PrtgHostMappingAdminController`、`PrtgTransferController`。部署端若自訂了依 logger 名稱過濾的規則請一併更新，URL 不變。
- **NetIQ 匯入 API 要帶完整的群組指派**：`POST /api/admin/netiq/import` 的 `groupAssignments` 要為每個有勾選主機的網段各帶一筆，`mode` 必填（`skip` 不分組、`existing` 既有群組、`new` 新群組）。少一個網段或 `mode` 不合法都回 400，整批不寫入。自己寫腳本呼叫的請先調整；畫面上的匯入精靈不受影響。
- **登錄 NetIQ 主機不再改既有主機的作業系統與分級**：主機頁的「批次登錄 NetIQ 主機」、`POST /api/admin/netiq/hosts/bulk` 與 `POST /api/admin/netiq/hosts`，作業系統與分級都只套用在新增的主機；既有主機要改請到主機清單逐台按「編輯」。已併入別台的主機不登錄：批次列入略過，單筆回 400。
- **已併入別台的主機不再算進未回報與未執行**：以前被重新啟用過的已併入主機（例如匯入或批次登錄造成的），不再出現在執行總表，儀表板與主機頁的「未回報」台數可能變少。資料不變，不必處理。
- **主機群組與負責人不再有單獨的端點**：`PUT /api/admin/hosts/{id}/groups` 與 `PUT /api/admin/hosts/{id}/owners` 已移除。自己寫腳本的請先 `GET /api/admin/hosts/{id}` 取得現值與 `version`，再把整筆送到 `POST /api/admin/hosts`；`groupIds`、`ownerUserIds` 省略代表不動。沒帶 `version` 或別人剛改過都回 409。批次端點不變。
- **建立抑制不會默默蓋掉既有的一筆**：`POST /api/rules/{ruleId}/suppressions` 與 `POST /api/suppressions` 遇到同一目標與範圍已有未到期的抑制回 409，訊息寫出舊的那一筆；確定要換掉時把它的 `createdAt` 帶在 `replacesCreatedAt`。
- **Release 發行要有版本識別**：取不到 commit 時 `dotnet publish -c Release` 會失敗，請加 `-p:SourceRevisionId=<commit>`；確定要在沒有識別的情況下發行，加 `-p:AllowUnknownRevision=true`。Debug 發行與一般建置不受影響，取得順序見「[以 IIS 子 Application 部署](#以-iis-子-application-部署)」。
- **診斷匯出的結構版本是 4**：排程作業「匯出分析資料」的每日列（`dailyHealth`）只含處理日在匯出期間內的日子，比先前少一列；列數等於匯出天數，今天還沒有取數趟時少一列。訊號組的 `stages` 只有升級前的紀錄會出現 `netiq+prtg` 這種並行寫法，升級後的紀錄各自歸到本機、NetIQ 或 PRTG。自己寫程式讀匯出檔的請一併調整。
- **導覽名稱**：處理人側欄與通知回入口使用「我的交辦」；管理者是「交辦總覽」。
- **排程補跑**：錯過窗口只在結束後 4 小時內自動補跑一次；初始設定精靈會要求確認儲存、認證、排程與外部取數前提。

## 日常操作

### 排程與立即執行

分析由 Web 觸發，兩種方式擇一或並用（「系統 > 排程作業」）：

- **排程**：設定每日執行窗口（最多 4 組，支援跨午夜）。Start 到點觸發一次完整執行，End 到點對進行中的執行發出優雅停止。勾選「啟用排程」並儲存。
- **立即執行**：手動觸發，不受時間窗限制；範圍可選全部主機、網段範圍（僅 NetIQ 主機），或到主機詳情頁針對單台主機觸發。

兩者都呼叫同一個 `AnalysisOrchestrator`，行為一致。注意事項：

- 回補能抓到多久以前，取決於各 Event Log 的設定大小，太舊的事件可能已被覆蓋。
- AI 呼叫失敗時，規則命中「重大」旗標 → 風險「高」；High 問題或頻率異常 → 風險「中」。
- 執行結束會在「排程作業」頁輸出結果總表：每個日期每台主機的風險等級，紅（高）、黃（中）、灰（低）三色徽章。

### 風險報告

風險等級「中」以上的主機日自動產生報告全文，存入資料庫（`lf_reports`）。一主機一天一份，同一天重新分析會就地取代。報告在「風險日詳情」頁以可收合卡片呈現，可複製、下載成 txt、列印；權限異動報告在「權限異動檢核」頁的列展開內容裡。

下載檔名標注風險等級與當日的問題類別，不必打開就看得出哪天最重要：

```
2026-07-12_中風險_服務.txt
2026-07-14_高風險_儲存裝置+安全.txt
```

類別共八種：儲存裝置、硬體、安全、服務、備份、設定、資源、其他（`IssueCategory`，由規則表分類）。報告依類別分區塊，嚴重度最高的類別排最前：

```
■ 整體摘要                 ← 跨類別的分析結論（風險等級的依據）＋頻率異常＋建議
━━━━━━━━━━━━━━━━━━━
■【儲存裝置】重點問題 N 項
   問題清單（嚴重度/時段/趨勢/規則說明）
   ── 深入分析（儲存裝置）──
   ── 相關原始 Log ──            ← 只列此類別的 log
━━━━━━━━━━━━━━━━━━━
■【安全】重點問題 N 項
   ...同上
```

- **規則命中的類別直接查靜態知識庫**：同一 Event ID 的原因與處置幾乎不變，寫死比每次重新生成更快、更一致、零幻覺，AI 不可用時也不會從缺。
- **只有「其他」類別（未命中規則）才另外呼叫 AI 深入分析**，失敗時該區塊註明從缺。
- **主分析不拆**：跨類別關聯（如「新服務安裝＋帳號建立」）必須在同一次呼叫裡判讀。
- **重點問題的挑選**：嚴重度 High 以上、頻率上升中、或首次出現的 Medium 以上，每類別最多 4 項；原始 log 總預算 20 筆平均分給各類別，避免單一高頻事件佔滿。

### 規則庫與抑制設定

規則與抑制設定存在**資料庫**（`lf_blobs` 的 `rules`／`suppressions`），調整規則**不需要重新編譯部署**。站台啟動時冪等初始化規則庫（不存在才寫入內建種子），全新環境開站即可使用。設計定案（語意邊界、種子與匯入政策、資料庫映射）見 [RULES-SPEC](docs/RULES-SPEC.md)。

**日常維護走「系統管理 > 規則維護」**（需 Maintain 能力），分「Windows 規則｜Linux 規則｜告警抑制」三個分頁：

1. 清單可依類別、嚴重度、來源（內建／自訂）、啟用狀態、有無抑制篩選；「已修改」徽章標出改過的規則。
2. 新增規則：`Id` 強制 `custom-` 開頭，填類別、嚴重度、門檻、「命中即列為高風險日（重大）」與四個知識庫欄位（白話說明、影響、常見原因、處置步驟）。比對欄位依分頁決定平台：Windows 填來源比對＋Event ID；Linux 填 Program 比對＋訊息子字串（或正規化事件名）。平台與 `Origin` 建立後不可變更。
3. 停用規則：直接切換 `Enabled`，不必刪除。
4. **儲存前後端都會驗證**（欄位合格、遮蔽偵測、關聯層事件 ID 覆蓋，`RuleValidator`），不過就拒絕儲存並逐條列出問題。

注意事項：

- **想微調某條 `builtin` 規則，不要直接改那條**：套用內建規則升級時若勾選「覆蓋已修改的內建規則」會被覆蓋回去。正確做法是停用它，另外複製一條 `custom-` 規則修改。「回復預設」可把改壞的 builtin 規則還原成原廠內容。
- **比對順序＝清單順序**（第一個命中的規則生效）。遮蔽偵測會警告「永遠不會被命中」的規則。Windows 與 Linux 規則各自排序；Linux 要留意 program 名稱的包含關係（`"sudo"` 包含 `"su"`），具體的排在泛用的前面。
- **停用規則不會讓事件從趨勢層與關聯層消失**，只是不再有規則分類與知識庫說明。

**匯入內建規則更新**：程式改版後規則維護頁頂端會出現「內建規則有更新（vX → vY）」橫幅。按「預覽差異」看將新增、更新、略過、衝突的規則；不勾選「覆蓋已修改的內建規則」時只新增缺少的 builtin 規則。`custom` 規則永遠不會被碰到，覆蓋時也會保留你對該條 `Enabled` 的設定。規則庫版本落後、頻道已啟用卻沒有對應規則時，分析執行會提示並在當日申報。

**告警抑制**：某條規則已確認是已知雜訊、又不想整條停用時用抑制。範圍三選一：**主機**、**主機群組**（同類主機批次抑制）、**全站**。抑制只關掉通知與風險升級，事件仍照常聚合、命中規則、寫入歷史，體檢報告與管理頁看得到「被抑制的規則本期發生了幾次」。到期天數可省略（永久生效直到手動解除）；到期後恢復告警，執行時會提示。

### NetIQ 主機清單

要處理哪些主機由「系統管理 > 主機」維護（新增、停用、批次登錄）。實際會被查詢的清單與排除原因（尚未確定所屬 Sentinel、IP 與其他主機衝突）都顯示在主機頁，沒查到不等於沒事，畫面上看得出來。IP 衝突時只查最早建立的那一台。每台主機標出作業系統（`[Windows]`／`[Linux]`），作業系統決定套哪個平台的規則。

**主動探索匯入**（「NetIQ 維護 > 匯入」）：

1. 選一台已設好探索帳密的 Sentinel，輸入要掃描的網段（前綴如 `192.168.0` 或 CIDR `192.168.0.0/24`）。
2. 掃描後依網段勾選，指派群組與作業系統，送出即新增、更新或重新啟用主機。

- 掃描只涵蓋掃描窗口內有事件回報的主機（`repip:{prefix}.*` 前綴查詢＋自適應時間窗，細節見 [NETIQ-API-REFERENCE](docs/NETIQ-API-REFERENCE.md)），涵蓋範圍顯示在結果上方；安靜的主機請在主機頁手動登錄。
- 結果記入「資料匯入」頁的匯入紀錄；新主機的顯示名稱在掃描當下就從 Sentinel 帶入，規則檢查與趨勢分析等下次執行才有結果。
- 超過 20 台的網段預設收合，另有「全選新主機」與「全不選」快捷。作業系統預設值取自該台 Sentinel 的設定，只套用在新增的主機。
- **離線示範資料是顯式開關**：掃描預設一律連真實 Sentinel。離線展示時到「NetIQ 維護」開啟「使用離線示範資料」（結果上方有醒目警告）。**正式環境不允許開啟**：開關只在非 Production 顯示，後端寫入與 DI 選型也會拒絕。

**事件取數**：

- 本機分析結束後接機房迴圈，逐日、每批最多 50 台 IP 向 Sentinel 取事件，映射後餵進與本機相同的分析服務。Windows 與 Linux 主機依 `Os` 分組各自建查詢與映射（Linux 欄位對應見 NETIQ-API-REFERENCE §4a）。
- 每台主機每次最多回補 `BackfillDays` 天（預設 1，「NetIQ 維護」可調）。
- 多台 Sentinel 依 `MaxParallelServers` 平行（預設 2，上限 3）；同一台 Sentinel 內的批次可依 `MaxParallelQueriesPerServer` 再平行（預設 1，上限 4）。只有 1～2 台 Sentinel 但主機量大的環境靠後者縮短耗時。
- **放大平行度前先向 Sentinel 管理者確認查詢帳號的併發配額**：兩個上限全開時最多同時有 12 個 search job 與 12 個 SAML session。撞到配額的症狀不是明確錯誤，而是零星查詢失敗被記成主機日失敗。

**API 欄位對應驗證**：換一套 Sentinel 環境、或懷疑欄位對應與現場不符時，到「NetIQ 維護 > 診斷」選一台 Sentinel、選填樣本 IP，按「執行診斷」跑小規模驗證查詢。Windows／Linux 的欄位對應與查詢語法已對真實 Sentinel 驗證；生產環境長期試點的待核對清單見 [BACKLOG](docs/BACKLOG.md)。

### 大規模上線（批次登錄大量主機）

一次登錄大量主機（例如 2,000 台）時，直接開 AI 跑歷史回補會拖很久。建議分三階段：

1. **純統計模式回補歷史基準（建議排週末）**：到「設定 > AI 服務」清空 `AiBaseUrl` 並存檔，系統改走統計模式（規則、趨勢、關聯照常執行，只是不呼叫 AI）。到「NetIQ 維護」把 `BackfillDays` 設為 14（趨勢分析只需要 13～14 天可靠歷史），視 Sentinel 狀況調整平行度，再到「排程作業」按「立即執行」。
2. **量測一週，決定夜間執行窗口**：`BackfillDays` 調回 1，維持統計模式跑滿一週，觀察：
   - **非低風險日佔比**（儀表板的風險等級分布）：約等於開啟 AI 後每晚實際會呼叫 AI 的主機日比例。
   - **查詢耗時基準**：執行紀錄的總耗時除以主機數。
   - **AI 時間分兩段估**：「非低風險日佔比 × 主機數 × 主分析耗時（5～15 秒）」加上「觸發深入分析的主機日 × 深入分析耗時（15～70 秒）」，再加上查詢耗時，反推每晚總耗時。這只是初始窗口的估算起點，實際以執行紀錄為準。
3. **開啟 AI，轉入日常排程**：填回 `AiBaseUrl`，依量測結果設定執行窗口並啟用排程。之後的缺漏日回補由既有機制處理，`BackfillDays=1` 已足夠。

### 權限與角色異動監控

除了 Security log 事件規則，`PermissionMonitorService` 另外**直接比對當前狀態與上次的快照**來監控權限異動。每次執行都做一次，反映執行當下的狀態，與歷史回補無關。

**為什麼不能只靠 Security log**：權限與角色事件需要「物件存取稽核」原則正確配置，讀取 Security log 本身也要先給執行帳號讀取權（見「[Security log 讀取權限](#security-log-讀取權限)」）。直接比對快照不依賴稽核原則，讀取資料夾 ACL 與群組成員也只需要該資料夾的讀取權限。兩者互補：都可用時雙重確認，只有一者可用時仍有基本防護。

**監控範圍**：

- **本機 Administrators 群組成員**：新增成員標記【提權】，移出成員標記【權限變更】（可能是入侵者得手後清除紀錄）。
- **監控資料夾的 ACL**：擁有者變更、權限規則新增或移除一律列出，交給人工確認。執行檔所在目錄一律自動監控；其他資料夾在「系統管理 > 設定 > 分析參數」加入（一行一個路徑，支援 `%ProgramFiles%` 這類環境變數）。建議加入網站根目錄、應用程式安裝目錄、共享資料夾。
- 資料夾從「可存取」變成「無法存取」也會告警。

**運作方式**：快照存於資料庫（blob `permission_snapshot`），首次執行只建立基準、不告警。發現異動時「排程作業」的執行輸出會標示異動警示，並產生當日的權限異動報告（不經 AI）。報告最後逐項列出每筆異動的「對象／異動類型／異動前／異動後」並附確認提示，由了解環境的人判斷這筆異動是否為授權操作。

**已知限制**：

- 只監控本機 Administrators 群組，尚未涵蓋 Remote Desktop Users 等其他特權群組或網域群組。
- 使用者權限指派（如「以服務身分登入」）只能透過 Security log 的 4704／4705／4717／4718 事件偵測。
- 正式排程前建議先手動執行一次，確認讀得到環境中的資料夾與群組。

## 部署驗證

沒有獨立的驗證用 CLI，驗證方式如下：

- **內建規則的合法性**（不合格項目、被遮蔽的規則、Security 稽核 watchlist 涵蓋、關聯層引用的事件 ID 是否存在）：由 `KnownIssueCatalogTests`、`CorrelationAnalyzerRuleAlignmentTests` 等自動化測試涵蓋，換主機部署前跑 `dotnet test` 全綠即可。
- **你改過的規則**：儲存前一律經過 `RuleValidator`，驗證不過直接拒絕寫入。
- **AI 呼叫的完整 prompt 與原始回應**：平常的診斷 log 刻意不記錄。「排程作業」頁排程設定卡的「AI 診斷傾印」開關（AI 已設定時顯示）開啟後，下一次執行會把每次 AI 呼叫的完整內容輸出到資料根目錄的 `diag\`。驗證完記得關閉，它不會自動關閉。

## 診斷用檔案 Log（NLog）

執行輸出（排程作業頁、排程狀態卡）是給人即時看的摘要；深入排查時看 `logs\web.log`（昨天以前每日一檔在 `logs\archive\web-yyyy-MM-dd.log`），記錄比執行輸出更細的資訊：

- 每次 AI 呼叫的耗時、回應長度、重試原因。
- **JSON 解析或內容檢查失敗時的具體診斷**：解析失敗記回覆預覽（頭尾各一截）；內容檢查沒過記解析出的結構化物件，看得出是哪個欄位不合理。
- 每日分析的完整結果（風險等級、各項計數、耗時）。
- 頻率異常、關聯訊號、權限異動的完整清單。
- 未預期例外的完整堆疊（含 `AppDomain.UnhandledException` 兜底）。

**刻意不記錄的內容**：完整 prompt 文字與完整 Event Log 內容一律不寫入，只記字元數與筆數。prompt 每次可能數 KB，完整記錄會讓 log 快速暴增；Event Log 內容已保存在分析紀錄資料庫與報告全文裡。

**檔案切分與容量**：

- 每天歸檔：當天在 `web.log`，跨日歸檔成 `archive\web-yyyy-MM-dd.log`。
- `Warn` 以上另寫一份 `error.log`（同樣每日歸檔），單獨追錯用。
- 單檔超過 **10MB** 提早歸檔，歸檔檔保留 **90 天**。

**層級**：只寫 `Info` 以上（`Debug` 預設不輸出）。`Warn` 是重試、降級等已有備援的情況，`Error`／`Fatal` 是分析失敗或程式中斷。排查時直接找 `WARN`／`ERROR`／`FATAL` 開頭的行。

**目錄解析**：`nlog.config` 的 `${basedir}` 由 `NLog.Web.AspNetCore`（`builder.Host.UseNLog()`）解析為站台的內容根目錄，不受服務啟動方式影響。`internalLogToConsole="true"` 讓 NLog 自己的設定解析錯誤直接印在 console，不會悄悄吞掉。

### llama.cpp／KoboldCpp

程式呼叫 `{BaseUrl}/v1/chat/completions`（OpenAI 相容 API），實測環境是 **KoboldCpp**（llama.cpp-based，但參數命名與 chat completions adapter 跟原生 llama.cpp server 不完全相同）。

- **併發控制**：所有 AI 呼叫經全站 `IAiRequestGate`（互動優先，背景併發上限隨排程設定的 `AiConcurrency`，預設 1）；每個 `AIService` 實例內部一次只送一個請求。本機推論同時處理多個請求會互搶 GPU，序列化最穩定，也跟 KoboldCpp 的 `parallelrequests: 1` 吻合。
- 使用 `response_format: {"type": "json_object"}` 強制 JSON 輸出。
- **耗時量級**：27B 級模型生成速度約 125 tokens/秒。一般分析上限 `MaxTokens=2048`，深入分析上限 `DeepDiveMaxTokens=8192`。**主分析**（每個非低風險主機日一次）常見 5～15 秒；**深入分析**（只有「其他」類別命中規則外的問題才觸發）另加 15～70 秒。兩段要分開估，合計當成單次呼叫會把預算高估數倍。首次回補 120 天的總時間可能達數小時，屬預期。
- **思考通道外洩**：診斷 log 的回覆混有 `<|channel|>`、`<|message|>`、`<|start|>`、`<|return|>` 這類符號，代表模型的思考內容外洩到輸出（可能是 KoboldCpp 的 `chatcompletionsadapter: AutoGuess` 誤判了輸出格式）。優先檢查伺服器的啟動設定檔（KoboldCpp 是 `.kcpps`）找 `jinja_kwargs`，那裡的 key 才是這個模型實際認得的思考控制參數；實測環境認的是 `enable_thinking`（布林），送 `thinking_budget` 沒有作用。重複懲罰的參數名稱也因 server 而異：KoboldCpp 用 `rep_pen`，原生 llama.cpp 用 `repeat_penalty`，送錯都是靜默無效。

小模型最大化效能的十項對策（餵摘要不餵原文、規則先標記重點、JSON 契約＋grammar 強制等）與正式環境穩定性設計（Polly 重試、context 預算、JSON 容錯解析、失敗降級、單一執行個體 gate）見 [DETECTION-SPEC](docs/DETECTION-SPEC.md)。

## macOS 開發

正式環境是 Windows；macOS 可以開發、建置、跑測試與啟動站台。需要 .NET 10 SDK 與 Node.js 22.7 以上（Homebrew 安裝即可）。

SDK 用 `dotnet-install` 裝在 `~/.dotnet` 時，要自己加進 PATH：

```bash
echo 'export DOTNET_ROOT=$HOME/.dotnet; export PATH=$HOME/.dotnet:$PATH' >> ~/.zprofile
```

```bash
dotnet build
```

```bash
dotnet test
```

```bash
dotnet run --project LogForesight.Web --launch-profile http
```

- 要用 HTTPS 時先執行 `dotnet dev-certs https --trust`。
- `dotnet test` 透過 `LogForesight.Tests/test.runsettings` 帶入 `LF_REQUIRE_NODE=1` 與 `TZ=Asia/Taipei`，IDE 測試總管也會讀到。需要 Windows API 的測試標 `[WindowsFact]`／`[WindowsTheory]`，在 macOS 顯示為略過。
- AD 驗證與 AD 連線測試只在 Windows 可用。
- macOS 沒有 `python` 指令，工具腳本（如 `LogForesight.Tests/tools/test-timing.py`）改用 `python3`。
- 立即執行時本機主機分析與權限監控在 macOS 不適用，執行輸出會各記一行「此平台不支援…」。要看真實資料請接 NetIQ 或 PRTG。

## 開發測試與驗收準則

容量審查結果見 docs/archive/FEEDBACK-54-PLAN.md 作業 D。

- 每次執行前先判斷「必要測試，還是過度測試」，寫明要排除的具體風險、既有證據缺口與最小範圍；沒有新風險就不跑。
- 沿用相同受影響程式、依賴、設定與環境的有效證據；換階段、換代理、更新純文件或需要回報，都不是重跑理由。失敗後只補修正所影響的驗證。
- 優先查碼與真實呼叫端，再用少量資料驗跨層輸入／輸出、正常與必要反例、耐久副作用、取消及恢復；不以 helper 通過代替實際使用端正確。
- 3,000 主機／15,000 感測器／180 日是程式設計檢查的規模背景。逐環節確認分頁與批次有界、SQL 篩選與聚合用得到索引、避免 N+1 與全歷史載入、並行／配額／等待／重試有界、鎖定與交易不跨外部等待、資料冪等與恢復正確；對外核對正式請求契約、集合、時間與通道語意及失敗分類。
- 非正式主機效能與正式環境不同，不以大量生成、長時間壓測、全量掃描或反覆計時證明正式吞吐。程式審查與小範圍驗證不宣稱已量測正式容量、p95、RAM 或 I/O；記錄已排除的程式風險與殘餘環境限制。
- 邊界與平台行為可由官方或技術文件確定時，先查文件；不為確認已知上限建立極限大小 payload。既有小型資料保留重用。
- 具體問題確實無法小範圍驗證時，先提出最小資料量、時間與空間、隔離與清理方式、替代方案及不能證明的範圍，討論定案後才執行。
- 一個段落有完整相依且必要驗證通過就 commit、push 並核對遠端 SHA；證據足夠即停止測試。正確性、授權、安全、取消、精確資料集合與恢復契約仍須滿足。

## 已知但未做

刻意未做的項目與原因見 [docs/BACKLOG.md](docs/BACKLOG.md)。
