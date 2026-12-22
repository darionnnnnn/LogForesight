using System.Text.Json;
using LogForesight.Core.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using NLog;

namespace LogForesight.Core.Persistence;

/// <summary>
/// 依設定選擇儲存後端的執行期物件（Sqlite 預設／SqlServer 正式）。**每個行程（Web 站台、
/// 排程執行）建立一個實例並在整個生命週期內共用**——建構時依 provider 建連線、
/// EnsureCreated 建表（idempotent）並跑 <see cref="SchemaUpgrader"/>，之後 <see cref="Blob"/>／
/// <see cref="LogStore"/>／<see cref="RecordStore"/> 都重用同一個 DbContext 工廠，
/// 不需要每次重新確認 schema。
///
/// **業務資料走 SQL**（PRTG 暫存復原佇列除外）：分析紀錄以正規化列＋JSON 存（lf_daily_records/lf_top_issues），
/// webdata 各 store 透過 <see cref="EfJsonBlobStore"/>（整份型 → lf_blobs）與
/// <see cref="EfJsonLogStore"/>（append-only → lf_log_lines）走資料庫，store 業務邏輯不受
/// 後端影響。LINQ 保持 provider 中立，SQLite 上跑合約測試驗證語意。
/// </summary>
public class StorageBackend
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    // 每趟分析都會 new 一個 StorageBackend：設定類提示整個行程只記一次，不每趟洗版
    private static int _sqliteKeysIgnoredWarned;
    private static int _softHeapLimitLogged;

    private readonly Func<LfDbContext> _dbFactory;
    private readonly string _dbDesc;

    /// <summary>資料根目錄（升級前的 <c>export\</c> 報告檔落點，供一次性遷移掃描）</summary>
    private readonly string _dataRoot;

    /// <summary>暫存恢復佇列使用的資料根目錄；業務資料仍以 SQL 為準。</summary>
    public string DataRoot => _dataRoot;

    /// <summary>
    /// 交辦、靜音、觀察中這條路徑的時鐘：本類別建出的案件／處理／交辦／處理歷程 store 都用它判斷「現在」「今天」。
    /// 預設系統時鐘（行為不變）；站台由 DI 注入同一個 <see cref="TimeProvider"/>，情境測試可換成可撥動的假時鐘。
    /// 以 init 設定、不加建構式參數，才不必改動既有的建構點。
    /// </summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>目前是否為 Sqlite 後端（建構時依設定決定；健康頁記憶體詳情用）。</summary>
    public bool IsSqlite { get; }

    /// <summary>
    /// 讀取 SQLite 原生堆的目前用量與歷史高水位（位元組）。非 Sqlite 後端回 (null, null)。
    /// SQLitePCL provider 尚未初始化時原生呼叫會擲例外，一律吞掉回 (null, null)——
    /// 記憶體監測不得影響健康頁。
    /// </summary>
    public (long? Used, long? Highwater) TryReadSqliteHeap()
    {
        if (!IsSqlite) return (null, null);
        try
        {
            return (SQLitePCL.raw.sqlite3_memory_used(), SQLitePCL.raw.sqlite3_memory_highwater(0));
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    public const int ForegroundCommandTimeoutSeconds = 60;
    public const int AnalysisCommandTimeoutSeconds = 300;

    /// <summary>Sqlite 未指定 ConnectionString 時，db 檔所在的子資料夾（相對於 DataRoot）。
    /// 資料檔集中在此，與診斷 log 等產出目錄分開。</summary>
    private const string DefaultSqliteDirectoryName = "Db";

    /// <summary>Sqlite 未指定 ConnectionString 時的 db 檔名</summary>
    private const string DefaultSqliteFileName = "logforesight.db";

    /// <summary>Sqlite 預設 db 檔的完整路徑（DataRoot 底下）。Program.cs 的資料根目錄健檢
    /// 用同一個方法算落點，路徑規則不會兩邊各走各的。</summary>
    public static string DefaultSqlitePath(string dataRoot) =>
        Path.Combine(dataRoot, DefaultSqliteDirectoryName, DefaultSqliteFileName);

    /// <param name="settings">儲存後端設定（Type／ConnectionString）</param>
    /// <param name="fallbackDir">Sqlite 模式下用來決定預設 db 檔位置的退路（ConnectionString 未設時）</param>
    /// <param name="maxPoolSize">連線池上限（docs/archive/SCALE-FIX-PLAN-2026-08-06.md S-3）。
    /// null＝不干預（前景站台用）。夜間分析與站台跑在**同一個行程**（本輪已定案不拆 worker），
    /// 兩者共用同一個連線池；分析在 6000 台環境下會連續數小時持續佔用連線，
    /// 前景請求就得排隊等連線——症狀是「整站變慢」而不是「分析變慢」，
    /// 而且從站台這一端完全看不出原因。給分析一個**獨立且較小**的池，
    /// 讓它就算全開也吃不完 SQL Server 端的連線。
    /// 僅對 SqlServer 生效：Sqlite 走本機檔案且本類別一律關掉 pooling（見
    /// <see cref="DisableSqlitePoolingIfUnset"/>），沒有池可限。</param>
    public StorageBackend(StorageSettings settings, string fallbackDir, int? maxPoolSize = null)
        : this(settings, fallbackDir, maxPoolSize, null)
    {
    }

    internal StorageBackend(StorageSettings settings, string fallbackDir, DbCommandInterceptor commandInterceptor)
        : this(settings, fallbackDir, null, commandInterceptor)
    {
    }

    private StorageBackend(StorageSettings settings, string fallbackDir, int? maxPoolSize,
        DbCommandInterceptor? commandInterceptor)
    {
        DbContextOptions<LfDbContext> options;
        IsSqlite = settings.IsSqlite;
        long softHeapLimit = 0;
        if (settings.IsSqlite)
        {
            var (cacheSizeKb, mmapSizeBytes, softHeapLimitBytes) = SqlitePragmaInterceptor.ResolveMemorySettings(settings);
            softHeapLimit = softHeapLimitBytes;
            string cs;
            if (string.IsNullOrWhiteSpace(settings.ConnectionString))
            {
                var dbPath = DefaultSqlitePath(fallbackDir);
                // Sqlite 不會替我們建目錄，首次啟動時 Db\ 還不存在。
                // 失敗時要講出「這是 DataRoot 的寫入權限問題」——只丟原生的「拒絕存取路徑 X」
                // 看不出該去改哪個設定。
                var dbDir = Path.GetDirectoryName(dbPath)!;
                try
                {
                    Directory.CreateDirectory(dbDir);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // 依例外型別講出可能原因：IOException 不一定是權限（例如 DataRoot 底下已有同名的
                    // 「Db」檔案），只講權限會把診斷帶偏。這則訊息會原樣顯示在排程狀態卡（RunFailureReasons），
                    // 所以不嵌入框架原文；原文留在內層例外與記錄檔。
                    var cause = ex is UnauthorizedAccessException
                        ? "執行帳號沒有寫入權限"
                        : "路徑下可能已有同名檔案，或磁碟無法寫入";
                    throw new LogForesight.Core.Service.RunConfigurationException(
                        $"無法建立資料庫目錄「{dbDir}」（{cause}）：請確認執行帳號對 " +
                        $"Storage:DataRoot（{fallbackDir}）有寫入權限，且該路徑下沒有同名檔案。", ex);
                }
                cs = $"Data Source={dbPath}";
            }
            else
            {
                cs = settings.ConnectionString;
            }
            cs = DisableSqlitePoolingIfUnset(cs);
            // 連線層 PRAGMA 調校（回饋三十六輪批次B）：關池後 page cache 逐連線歸零，
            // 只能在每次連線開啟時重設——理由與各 PRAGMA 取值見 SqlitePragmaInterceptor
            var sqliteOptions = new DbContextOptionsBuilder<LfDbContext>()
                .UseSqlite(cs)
                .AddInterceptors(new SqlitePragmaInterceptor(settings.SqliteWal, cacheSizeKb, mmapSizeBytes));
            if (commandInterceptor is not null) sqliteOptions.AddInterceptors(commandInterceptor);
            options = sqliteOptions.Options;
            _dbDesc = $"Sqlite（{cs}）";
            _schemaMutexName = BuildSchemaMutexName(isSqlite: true, cs);
        }
        else
        {
            if ((settings.SqliteCacheSizeKb != null || settings.SqliteMmapSizeBytes != null || settings.SqliteSoftHeapLimitBytes != null)
                && Interlocked.Exchange(ref _sqliteKeysIgnoredWarned, 1) == 0)
                Log.Warn("[SQL] Storage:SqliteCacheSizeKb／SqliteMmapSizeBytes／SqliteSoftHeapLimitBytes 僅 Sqlite 適用，SqlServer 後端已忽略");
            var cs = ApplyMaxPoolSizeIfUnset(settings.ConnectionString, maxPoolSize);
            // 依用途分流逾時長度：
            // 前景站台（maxPoolSize == null）逾時設 60 秒，比預設寬一點吸收尖峰，但仍要在使用者放棄之前失敗。
            // 夜間分析（maxPoolSize != null）逾時設 300 秒，批次聚合本來就慢，用前景的標準會讓夜間分析在正常情況下失敗。
            var timeoutSeconds = maxPoolSize == null ? ForegroundCommandTimeoutSeconds : AnalysisCommandTimeoutSeconds;

            // 暫時性錯誤（failover／節流等）自動重試；Sqlite 是本機檔案，沒有這類網路層
            // 暫時性錯誤，不需要
            var sqlServerOptions = new DbContextOptionsBuilder<LfDbContext>()
                .UseSqlServer(cs, o => o
                    .EnableRetryOnFailure(maxRetryCount: 5)
                    .CommandTimeout(timeoutSeconds));
            if (commandInterceptor is not null) sqlServerOptions.AddInterceptors(commandInterceptor);
            options = sqlServerOptions.Options;
            _dbDesc = $"SqlServer（{MaskConnectionString(cs)}）";
            _schemaMutexName = BuildSchemaMutexName(isSqlite: false, cs);
        }

        _dataRoot = fallbackDir;
        _dbFactory = () => new LfDbContext(options);

        Log.Info("[SQL] 啟用 {Desc} 後端（全資料走 SQL，無檔案）。正在確保 schema…", _dbDesc);
        try
        {
            // 跨行程互斥（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §8.2 E3）：EnsureCreated 與 SchemaUpgrader
            // 都是「檢查缺什麼→缺才補」，這個序列**不是原子的**——Web 與批次（或多個 Web 實例）
            // 同時啟動時可能同時判定「缺」而重複執行 DDL，後者會撞「已存在」錯誤。
            //
            // 用**獨立的** mutex 名稱（不是排程那把 Global\LogForesight）：schema 確認不該排在
            // 一場正在跑的夜間分析後面等，那會讓站台啟動被分析時間綁架。
            var gate = new NamedMutexGate(_schemaMutexName);
            var exclusive = gate.RunExclusive(() =>
            {
                using var ctx = _dbFactory();
                if (ctx.Database.EnsureCreated()) WriteInitialSettings();
                // EnsureCreated 只在資料庫不存在時建表，對既有 DB 什麼都不做——
                // 這裡補上既有 DB 缺的欄位/索引（自製冪等 DDL）
                SchemaUpgrader.Upgrade(ctx);

                // 處理狀態的遷移**只在這裡做判定，不在這裡搬**
                // （docs/archive/SCALE-FIX-PLAN-2026-08-06.md §三／G1）：
                // 實際搬移可能是數分鐘（2000 台約 108 萬列／350 MB），
                // 掛在啟動路徑上會直接撞 Windows 服務 30 秒的啟動逾時而被 SCM 砍掉。
                // 這裡只做毫秒級的「需不需要搬」判定並寫下狀態，搬移交給背景服務。
                HandlingMigrator.Evaluate();
                PermissionChangeMigrator.Evaluate();
                ReportFileMigrator.Evaluate();
            }, SchemaMutexTimeout);

            if (!exclusive)
            {
                // 沒拿到鎖仍然執行了（schema 不能跳過，見 NamedMutexGate.RunExclusive 的說明）；
                // 記下來讓「兩個行程同時建表」的殘餘風險在事後查得到
                Log.Warn("[SQL] schema 確認未取得跨行程互斥（{Timeout} 秒內），已逕行執行——" +
                         "若同時有另一個行程正在啟動，請確認兩邊的 schema 升級 log 沒有異常",
                    SchemaMutexTimeout.TotalSeconds);
            }

            Log.Info("[SQL] schema 確認完成");

            // SQLite 原生堆軟上限是整個行程一份：provider 要等第一條連線開啟才初始化，所以放在 schema 確認之後設
            if (softHeapLimit > 0)
            {
                SQLitePCL.raw.sqlite3_soft_heap_limit64(softHeapLimit);
                if (Interlocked.Exchange(ref _softHeapLimitLogged, 1) == 0)
                    Log.Info("[SQL] SQLite 原生堆軟上限 {Mb} MB（Storage:SqliteSoftHeapLimitBytes）", softHeapLimit / 1048576);
            }
        }
        catch (Exception ex)
        {
            // 連線/建表失敗要顯性——這是 SQL 模式跑不起來的第一線索
            Log.Error(ex, "[SQL] 連線或建立 schema 失敗：{Msg}。請確認 Storage.ConnectionString 與資料庫可用性。", ex.Message);
            throw;
        }
    }

    /// <summary>
    /// 只在這次啟動新建資料庫時呼叫：寫入一份 AI 位址為空的初始設定，新站台顯示「尚未設定」而不是連線失敗。
    /// 直接寫 blob、不經 <see cref="SystemSettingsStore.Update"/>——UpdatedAt 與 Revision 代表「使用者存過設定」，不能蓋章。
    /// 寫入失敗不擋啟動：下次啟動資料庫已存在、不會再寫，所以記錄裡要講清楚怎麼補。
    /// </summary>
    private void WriteInitialSettings()
    {
        try
        {
            Blob("system_settings").Mutate(current =>
                (current ?? JsonSerializer.Serialize(new SystemSettings { AiBaseUrl = "" }, LfJsonOptions.Pretty), true));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[SQL] 新資料庫寫入初始設定失敗，AI 服務位址會是出廠值；若未使用本機 AI，請到「系統管理 > 設定」清空位址");
        }
    }

    /// <summary>schema 建立/升級的跨行程互斥名稱——刻意與排程的 <c>Global\LogForesight</c> 分開</summary>
    private const string SchemaMutexName = @"Global\LogForesight-Schema";

    private readonly string _schemaMutexName;

    /// <summary>
    /// schema 互斥的實際名稱。SQL Server 維持原常數（滾動升級期間新舊行程必須拿同一把鎖，
    /// 連線字串寫法差異也不能讓互斥失效）；SQLite 依資料檔絕對路徑分名——不同檔案本來就沒有互斥的必要，
    /// 共用一把會讓各自開暫存 DB 的測試整批排成單線。雜湊只用來組名稱，不寫 log。
    /// </summary>
    internal static string BuildSchemaMutexName(bool isSqlite, string connectionString)
    {
        if (!isSqlite) return SchemaMutexName;
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            var dataSource = builder.DataSource;
            string identity;
            if (builder.Mode == SqliteOpenMode.Memory || dataSource == ":memory:")
                identity = connectionString;
            else if (string.IsNullOrWhiteSpace(dataSource) || dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return SchemaMutexName; // URI 形式沒有可靠的路徑正規化，寧可多互斥也不能失去互斥
            else
                identity = Path.GetFullPath(dataSource);

            // Windows 路徑不分大小寫：同一個檔案的不同寫法必須拿到同一把鎖
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(identity.ToUpperInvariant())));
            return SchemaMutexName + "-" + hash[..16];
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or FormatException or IOException)
        {
            return SchemaMutexName;
        }
    }

    /// <summary>
    /// schema 互斥的等待上限。取不到不會跳過（見 <see cref="NamedMutexGate.RunExclusive"/>），
    /// 所以這個值只決定「願意為另一個行程的 schema 升級等多久」，設太長會拖慢
    /// Windows 服務啟動（預設 30 秒逾時），設太短則失去互斥的意義。
    /// </summary>
    private static readonly TimeSpan SchemaMutexTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// 資料層慢操作統計（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §8.2 E5）。每行程一份，
    /// 由本類別產生的所有 store 共用同一個實例——分散成多份就答不出「整站有幾次慢操作」。
    /// </summary>
    public SqlPerformanceMonitor Performance { get; } = new();

    /// <summary>建立使用此後端既有 provider 與連線設定的短生命週期 EF context。</summary>
    public LfDbContext CreateContext() => _dbFactory();

    /// <summary>store 的底層 blob（整份 JSON 存 lf_blobs 一列，key 為鍵）</summary>
    public EfJsonBlobStore Blob(string key) => new(_dbFactory, key, Performance);

    public EfJsonBlobStore Blob(string key, bool serializeSqlServerWriters) =>
        new(_dbFactory, key, Performance, serializeSqlServerWriters);

    /// <summary>store 的底層 append-only 逐行資料（lf_log_lines，key 為鍵）</summary>
    public EfJsonLogStore LogStore(string key) => new(_dbFactory, key, Performance);

    /// <summary>EF 分析紀錄 store。ownerHost 由批次傳入（缺日判定與趨勢基準只看這台主機自己的
    /// 紀錄），Web 查詢端不傳（維持不分主機）</summary>
    public EfAnalysisRecordStore RecordStore(HostKey? ownerHost = null) =>
        new(_dbFactory, _dbDesc, ownerHost, Performance);

    /// <summary>風險 log 暫存 store；ready 為 null 時維持舊的 Source UPPER 查詢路徑。</summary>
    public EfRiskyEventStore RiskyEventStore(Func<bool>? sourceKeyReady = null) =>
        new(_dbFactory, sourceKeyReady);

    // ── 處理狀態三表（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P3）──────────────────────
    // 這三個過去是 Blob("issue_handling") 等整份型 store，現在走真表；
    // 介面不變，呼叫端與 DI 註冊只換建構方式。

    public EfIssueHandlingStore IssueHandlingStore() => new(_dbFactory, Performance, Clock);

    public EfIssueCaseStore IssueCaseStore() => new(_dbFactory, Clock);

    /// <summary>交辦單 store（↔ lf_work_orders ＋ lf_work_order_events）</summary>
    public EfWorkOrderStore WorkOrderStore() => new(_dbFactory, Clock);

    public EfRecordHandlingStore RecordHandlingStore() => new(_dbFactory, LogStore("handling_log"), Clock);

    /// <summary>權限異動檢核 store（↔ lf_permission_changes）</summary>
    public PermissionChangeStore PermissionChanges() =>
        new(_dbFactory, Performance, () => PermissionChangeDedupeBackfiller().Ready);

    /// <summary>權限異動去重鍵雜湊欄的背景回填與就緒旗標；全站同一個實例（旗標只升不降，所有 store 共用）。</summary>
    public PermissionChangeDedupeBackfiller PermissionChangeDedupeBackfiller() =>
        LazyInitializer.EnsureInitialized(ref _permissionChangeDedupeBackfiller, () => new PermissionChangeDedupeBackfiller(_dbFactory));

    private PermissionChangeDedupeBackfiller? _permissionChangeDedupeBackfiller;

    /// <summary>報告全文 store（↔ lf_reports）：同時是 <see cref="IReportSink"/> 與
    /// <see cref="IReportReader"/> 的實作</summary>
    public EfReportStore ReportStore() => new(_dbFactory);

    /// <summary>PRTG 鏡像資料 store（↔ lf_prtg_* 五張表）</summary>
    public EfPrtgStore PrtgStore() => new(_dbFactory, Performance);

    /// <summary>校準狀態判定與數值匯出（docs/archive/FEEDBACK-37-PLAN.md 批次A）。
    /// 相依的三個 store／查詢由呼叫端持有——本類別只提供資料庫連線工廠。</summary>
    public CalibrationService CalibrationService(
        IIssueAggregateQuery issueQuery,
        ISystemSettingsStore settingsStore,
        IKnownIssueRuleStore ruleStore) =>
        new(_dbFactory, PrtgStore(), issueQuery, settingsStore, ruleStore, clock: Clock);

    /// <summary>問題聚合查詢（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P4／根因 C）。
    /// <paramref name="hosts"/> 用於查詢當下把 host_id 解析回存活主機（主機合併鏈），
    /// 呼叫端另外持有——本類別不擁有主機清單的生命週期。</summary>
    public EfIssueAggregateQuery IssueAggregateQuery(IHostStore hosts, Func<bool>? sourceKeyReady = null) =>
        new(_dbFactory, hosts, Performance, sourceKeyReady);

    /// <summary>
    /// 處理狀態自 blob 搬進真表的遷移器（docs/archive/SCALE-FIX-PLAN-2026-08-06.md §三）。
    /// **每個後端一份**：遷移狀態要跨呼叫共享，不能每次都 new 一個新的。
    /// </summary>
    public HandlingBlobMigrator HandlingMigrator => _handlingMigrator ??=
        new HandlingBlobMigrator(_dbFactory, Blob, new HandlingMigrationStateStore(Blob("handling_migration")));

    private HandlingBlobMigrator? _handlingMigrator;

    /// <summary>
    /// 權限異動自 JSONL log 與 blob 搬進真表的遷移器。
    /// **每個後端一份**：遷移狀態要跨呼叫共享，不能每次都 new 一個新的。
    /// </summary>
    public PermissionChangeMigrator PermissionChangeMigrator => _permissionChangeMigrator ??=
        new PermissionChangeMigrator(_dbFactory, Blob, new PermissionChangeMigrationStateStore(Blob(PermissionChangeMigrator.StateBlobKey)));

    private PermissionChangeMigrator? _permissionChangeMigrator;

    /// <summary>
    /// 既有 <c>export\</c> 報告檔搬進 lf_reports 的遷移器（背景一次性工作，同樣每個後端一份）。
    /// </summary>
    public ReportFileMigrator ReportFileMigrator => _reportFileMigrator ??=
        new ReportFileMigrator(_dbFactory, new ReportMigrationStateStore(Blob(ReportFileMigrator.StateBlobKey)), _dataRoot);

    private ReportFileMigrator? _reportFileMigrator;

    /// <summary>既有 NetIQ 權限異動列的重剖回填（背景一次性工作，同樣每個後端一份）</summary>
    public PermissionChangeReparser PermissionChangeReparser => _permissionChangeReparser ??=
        new PermissionChangeReparser(_dbFactory, new PermissionChangeReparseStateStore(Blob(PermissionChangeReparser.StateBlobKey)));

    private PermissionChangeReparser? _permissionChangeReparser;

    /// <summary>舊版「權限異動（彙總）」列一次性清理的狀態（見 PermissionLegacySummaryCleanupState）</summary>
    public PermissionLegacySummaryCleanupStateStore PermissionLegacySummaryCleanupState =>
        _permissionLegacySummaryCleanupState ??= new PermissionLegacySummaryCleanupStateStore(
            Blob(PermissionLegacySummaryCleanupBlobKey));

    private PermissionLegacySummaryCleanupStateStore? _permissionLegacySummaryCleanupState;

    public const string PermissionLegacySummaryCleanupBlobKey = "permission_legacy_summary_cleanup";

    /// <summary>lf_top_issues 聚合欄的背景回填（P4）——啟動路徑不做，見 §8.2 E3</summary>
    public TopIssueBackfiller TopIssueBackfiller() => new(_dbFactory);

    /// <summary>lf_daily_records 抽出欄的背景回填（回饋十九輪批次B），骨架與時機同上</summary>
    public DailyRecordBackfiller DailyRecordBackfiller() => new(_dbFactory);

    /// <summary>
    /// 機房首見日的冪等合併（與順序無關）。
    /// 從啟動路徑移至背景服務，避免造成啟動逾時。
    /// 回傳這次是真的跑了合併還是被浮水印閘門跳過，供背景服務申報狀態。
    /// </summary>
    public IssueFirstSeenSeedMergeOutcome MergeIssueFirstSeenSeed(bool force = false)
    {
        using var ctx = _dbFactory();
        return SchemaUpgrader.MergeIssueFirstSeenSeed(ctx, force);
    }

    /// <summary>
    /// 關閉 Sqlite 連線池：Microsoft.Data.Sqlite 預設開啟連線池，連線 Close() 回池前的
    /// Deactivate() 要把 EF Core 註冊在該實體連線上的 user function 移除；併發下若同一顆
    /// 實體連線還有其他 statement 未 finalize，會撞 SQLiteException「unable to delete/modify
    /// user-function due to active statements」（排程背景讀寫＋Web 前景查詢同時發生時最容易
    /// 觸發）。關閉池化後 Close() 直接關實體連線，沒有「清乾淨還池」這一步，此錯誤的根因隨之
    /// 消失。使用者若已在 ConnectionString 明寫 Pooling，尊重其設定、不覆寫。
    /// </summary>
    internal static string DisableSqlitePoolingIfUnset(string connectionString)
    {
        var alreadySet = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(p => p.TrimStart().StartsWith("Pooling", StringComparison.OrdinalIgnoreCase));
        if (alreadySet) return connectionString;

        var builder = new SqliteConnectionStringBuilder(connectionString) { Pooling = false };
        return builder.ConnectionString;
    }

    /// <summary>
    /// 為背景工作（夜間分析）的連線字串套上連線池上限（docs/archive/SCALE-FIX-PLAN-2026-08-06.md S-3）。
    ///
    /// 這是「同一行程內前景與背景共用資料庫」的必要隔離：SqlServer 的連線池預設 Max Pool Size=100
    /// 且**以連線字串為鍵**——連線字串一模一樣的兩個 DbContext 工廠會共用同一個池，
    /// 加上這個參數之後才是兩個獨立的池。因此這裡不是「限制分析用幾條」而已，
    /// 而是「把分析從前景那個池裡分出去」，兩件事一起發生。
    ///
    /// 使用者若已在 ConnectionString 明寫 Max Pool Size，尊重其設定不覆寫——但那也意味著
    /// 兩邊連線字串相同、池子不會分開，這是使用者自己的選擇（此時記 log 讓事後查得到）。
    /// </summary>
    internal static string ApplyMaxPoolSizeIfUnset(string connectionString, int? maxPoolSize)
    {
        if (maxPoolSize is not > 0) return connectionString;

        var alreadySet = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(p => p.TrimStart().Replace(" ", "").StartsWith("MaxPoolSize", StringComparison.OrdinalIgnoreCase));
        if (alreadySet)
        {
            Log.Info("[SQL] 連線字串已自行指定 Max Pool Size，不套用背景工作的池上限 {N}——" +
                     "背景分析與前景站台將共用同一個連線池", maxPoolSize);
            return connectionString;
        }

        return new SqlConnectionStringBuilder(connectionString) { MaxPoolSize = maxPoolSize.Value }.ConnectionString;
    }

    /// <summary>
    /// 連線字串遮罩：log 與 Location 顯示用，不外流密碼。
    /// 以官方建構器解析——密碼可用引號包住並含分號（<c>Password="a;b"</c>），自己以分號切段會把後半段當成別的鍵留下
    /// </summary>
    internal static string MaskConnectionString(string cs)
    {
        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(cs); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            // 解析不了就整段不顯示：寧可少一行說明，也不冒險把殘段印出來
            return "連線字串格式無法解析";
        }
        builder.Remove("Password");
        return builder.ConnectionString;
    }
}
