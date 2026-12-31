using LogForesight.Core.Persistence;
using System.Net.Http;
using System.Text;

using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Configuration;
using LogForesight.Web.Models;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using LogForesight.Web.Services.Import;
using LogForesight.Web.Services.Mail;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LogForesight.Web.Extensions;

/// <summary>
/// DI 註冊（docs/WEB-SPEC.md §4.3）。抽成擴充方法讓 Program.cs 保持薄——
/// Program.cs 應該一眼看得出「這個應用由哪幾塊組成」，而不是三百行註冊碼。
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 驗證方式的選擇點：AD 動態設定（LDAP／AccountManagement）只在 Windows 可用，
    /// 非 Windows 直接用 fallback，不建立 <see cref="DynamicAuthenticationProvider"/>。
    /// <paramref name="isWindows"/> 可注入，讓非 Windows 分支能在 Windows 上測。
    /// </summary>
    internal static IAuthenticationProvider SelectAuthenticationProvider(
        ISystemSettingsStore settings, IAuthenticationProvider fallback, Func<bool> isWindows)
    {
        // 注入的委派分析器看不懂，故同時以 OperatingSystem.IsWindows() 讓 CA1416 通過。
        if (!isWindows() || !OperatingSystem.IsWindows())
        {
            return fallback;
        }

        return new DynamicAuthenticationProvider(settings, fallback);
    }

    /// <summary>Core 的儲存後端。依 Storage.Type 建立，Web 的其他部分對後端無感知</summary>
    public static IServiceCollection AddStorage(this IServiceCollection services, WebAppSettings settings)
    {
        var storage = settings.Storage;
        var dataRoot = storage.ResolveDataRoot();

        // 交辦、靜音、觀察中的「現在」「今天」一律取自 TimeProvider（可替換時鐘）：正式站台用系統時鐘，行為不變；
        // 用 TryAdd 讓測試先註冊的假時鐘不被蓋掉
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
            .TryAddSingleton<TimeProvider>(services, TimeProvider.System);

        // Singleton：全站共用同一個 StorageBackend（DbContext 工廠與 schema 確認只做一次）
        services.AddSingleton(sp => new StorageBackend(storage, dataRoot) { Clock = sp.GetRequiredService<TimeProvider>() });
        // 慢操作統計每行程一份、由 StorageBackend 持有；服務層要自行埋點（例如報表範圍篩選）時注入同一份
        services.AddSingleton(sp => sp.GetRequiredService<StorageBackend>().Performance);
        services.AddSingleton(sp => new HostDayWorkflowStore(sp.GetRequiredService<StorageBackend>()));
        services.AddSingleton<HostDayWorkflowService>();

        services.AddSingleton<IUserStore>(sp =>
        {
            var backend = sp.GetRequiredService<StorageBackend>();
            return new UserStore(backend.Blob("users"), backend.Blob("user_last_login"), backend.Blob("user_session_versions"));
        });
        services.AddSingleton<IUserGroupStore>(sp => new UserGroupStore(sp.GetRequiredService<StorageBackend>().Blob("user_groups")));
        services.AddSingleton<IHostStore>(sp => new HostStore(sp.GetRequiredService<StorageBackend>().Blob("hosts")));
        services.AddSingleton<IHostGroupStore>(sp => new HostGroupStore(sp.GetRequiredService<StorageBackend>().Blob("host_groups")));
        services.AddSingleton<IGroupAccessStore>(sp => new GroupAccessStore(sp.GetRequiredService<StorageBackend>().Blob("group_access")));
        services.AddSingleton<AuditLogStore>(sp => new AuditLogStore(sp.GetRequiredService<StorageBackend>().LogStore("audit"), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IImportLogStore>(sp => new ImportLogStore(sp.GetRequiredService<StorageBackend>().LogStore("import_logs")));
        services.AddSingleton<ISentinelStore>(sp => new SentinelStore(sp.GetRequiredService<StorageBackend>().Blob("sentinels")));
        services.AddSingleton<IIssueOwnerStore>(sp => new IssueOwnerStore(sp.GetRequiredService<StorageBackend>().Blob("issue_owners"), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<SetupWizardStateStore>(sp => new SetupWizardStateStore(sp.GetRequiredService<StorageBackend>().Blob("setup_wizard_state")));
        services.AddSingleton<ISystemSettingsStore>(sp => new SystemSettingsStore(sp.GetRequiredService<StorageBackend>().Blob("system_settings")));
        services.AddSingleton<IUserDisplayNameService, UserDisplayNameService>();
        services.AddSingleton<NetiqOptionsStore>(sp => new NetiqOptionsStore(sp.GetRequiredService<StorageBackend>().Blob("netiq_options")));

        // 分析紀錄與報告全文：批次寫、Web 讀
        services.AddSingleton<IAnalysisRecordQuery>(sp => sp.GetRequiredService<StorageBackend>().RecordStore());
        services.AddSingleton<EfReportStore>(sp => sp.GetRequiredService<StorageBackend>().ReportStore());
        services.AddSingleton<IReportReader>(sp => sp.GetRequiredService<EfReportStore>());
        services.AddSingleton<IReportUsageQuery>(sp => sp.GetRequiredService<EfReportStore>());
        services.AddSingleton<EfPrtgStore>(sp => sp.GetRequiredService<StorageBackend>().PrtgStore());
        services.AddSingleton<IPrtgTransferCapacityProvider, PrtgTransferCapacityProbe>();
        // 排程作業診斷匯出的去識別化：工廠是 Singleton（只持有 store 參照），遮罩器每次匯出由 Create() 建新實例
        services.AddSingleton(sp => new RunExportDeidentifierFactory(
            sp.GetRequiredService<IHostStore>(),
            sp.GetRequiredService<IHostGroupStore>(),
            sp.GetRequiredService<IUserStore>(),
            sp.GetRequiredService<ISentinelStore>(),
            () => sp.GetRequiredService<EfPrtgStore>().GetAllDevices(),
            sp.GetRequiredService<ISystemSettingsStore>()));
        services.AddSingleton<PrtgLegacyJsonTransferValidator>();
        services.AddHostedService<PrtgDiagnosticRetentionHostedService>();
        // 站台心跳與停機紀錄（健康頁「站台連續性」、診斷匯出、校準匯出讀它）
        services.AddHostedService<SiteContinuityHostedService>();

        // 寫入面：處理狀態（Web 寫）、權限異動（批次寫異動、Web 寫確認）
        //
        // 這三個自 P3 起走**真表**而非整份 blob（docs/archive/SCALE-ISSUE-FIRST-PLAN.md 根因 B）：
        // 它們會隨「主機數 × 天數」成長，6000 台 × 90 天下 issue_handling 的整份序列化
        // 會撞上 .NET 的 2 GB 單一物件上限。介面不變，呼叫端零修改。
        services.AddSingleton<IRecordHandlingStore>(sp => sp.GetRequiredService<StorageBackend>().RecordHandlingStore());
        services.AddSingleton<IIssueHandlingStore>(sp => sp.GetRequiredService<StorageBackend>().IssueHandlingStore());
        services.AddSingleton<IIssueNoteQuery>(sp => sp.GetRequiredService<StorageBackend>().IssueHandlingStore());
        services.AddSingleton<IIssueCaseStore>(sp => sp.GetRequiredService<StorageBackend>().IssueCaseStore());
        services.AddSingleton<IWorkOrderStore>(sp => sp.GetRequiredService<StorageBackend>().WorkOrderStore());

        // 問題聚合（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P4／根因 C）：一句 GROUP BY 取代
        // 「撈回整段期間的紀錄再於記憶體 GroupBy」
        services.AddSingleton<IIssueAggregateQuery>(sp =>
            sp.GetRequiredService<StorageBackend>().IssueAggregateQuery(
                sp.GetRequiredService<IHostStore>(),
                () => sp.GetRequiredService<TopIssueBackfiller>().IssueSourceKeyReady));
        services.AddSingleton<TopIssueBackfiller>(sp => sp.GetRequiredService<StorageBackend>().TopIssueBackfiller());
        // 與 StorageBackend.PermissionChanges() 內的就緒旗標是同一個實例
        services.AddSingleton<PermissionChangeDedupeBackfiller>(sp =>
            sp.GetRequiredService<StorageBackend>().PermissionChangeDedupeBackfiller());
        services.AddSingleton(sp => new WorkOrderBackfiller(sp.GetRequiredService<StorageBackend>().WorkOrderStore()));
        services.AddSingleton<INoiseMarkStore>(sp => new NoiseMarkStore(sp.GetRequiredService<StorageBackend>().Blob("noise_marks")));
        services.AddSingleton<AiCacheStore>(sp => new AiCacheStore(sp.GetRequiredService<StorageBackend>().Blob("ai_cache")));
        services.AddSingleton<AiUsageStore>(sp =>
            new AiUsageStore(sp.GetRequiredService<StorageBackend>().Blob(AiUsageStore.BlobKey)));
        services.AddSingleton<PermissionChangeStore>(sp =>
            sp.GetRequiredService<StorageBackend>().PermissionChanges());

        // 規則維護與執行監控
        services.AddSingleton<IKnownIssueRuleStore>(sp => new KnownIssueRuleStore(sp.GetRequiredService<StorageBackend>().Blob("rules")));
        services.AddSingleton<IRuleSeedStore>(sp => new RuleSeedStore(sp.GetRequiredService<StorageBackend>().Blob("rule_seeds")));
        services.AddSingleton<ISuppressionStore>(sp => new SuppressionStore(sp.GetRequiredService<StorageBackend>().Blob("suppressions")));
        services.AddSingleton<BatchRunStore>(sp =>
        {
            var backend = sp.GetRequiredService<StorageBackend>();
            return new BatchRunStore(backend.LogStore("batch_runs"), backend.LogStore("batch_run_logs"));
        });

        // 排程設定（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.3）
        services.AddSingleton<ScheduleOptionsStore>(sp => new ScheduleOptionsStore(sp.GetRequiredService<StorageBackend>().Blob("schedule_options")));

        // 郵件通知寄送狀態（回饋十五輪批次D）：每日/每週摘要的「上次寄送日」＋緊急通知的去重鍵
        services.AddSingleton<MailNotifyStateStore>(sp => new MailNotifyStateStore(sp.GetRequiredService<StorageBackend>().Blob("mail_notify_state")));
        services.AddSingleton(sp => new WorkOrderOutboxDropStore(sp.GetRequiredService<StorageBackend>().Blob(WorkOrderOutboxDropStore.BlobKey)));
        services.AddSingleton(sp => new WorkOrderOutboxStore(
            sp.GetRequiredService<StorageBackend>().Blob(WorkOrderOutboxStore.BlobKey),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<WorkOrderOutboxDropStore>()));

        // 每使用者偏好（回饋第 50 輪 C-4，目前只有個人常用語）：獨立 blob，不進使用者清單
        services.AddSingleton<UserPreferenceStore>(sp => new UserPreferenceStore(sp.GetRequiredService<StorageBackend>().Blob("user_prefs")));

        // 風險 log 暫存（docs/archive/WEB-SCHEDULER-PLAN.md §2）：批次寫、Web（AI 對話）讀
        services.AddSingleton<IRiskyEventStore>(sp =>
        {
            var backfiller = sp.GetRequiredService<TopIssueBackfiller>();
            return sp.GetRequiredService<StorageBackend>().RiskyEventStore(
                () => backfiller.RiskySourceKeyProgress.Completed);
        });

        return services;
    }

    /// <summary>驗證與授權：內建 Cookie Authentication（HttpOnly Cookie）＋ 能力解析</summary>
    public static IServiceCollection AddLogForesightAuth(this IServiceCollection services, WebAppSettings settings)
    {
        services.AddHttpContextAccessor();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
            .TryAddSingleton<TimeProvider>(services, TimeProvider.System);
        services.AddSingleton<ServerAdminAuthenticator>();
        services.AddSingleton<LoginThrottle>();   // 行程內節流狀態，必須是 Singleton 才跨請求累計
        // 權限版本號是跨請求共享狀態，必須是 Singleton
        services.AddSingleton<PermissionVersionStamp>(sp =>
            new PermissionVersionStamp(sp.GetRequiredService<StorageBackend>().Blob(PermissionVersionStamp.BlobKey)));
        services.AddScoped<ICurrentUser, HttpContextCurrentUser>();

        // 驗證方式可抽換（開放封閉）：換 Provider 不影響登入流程的其餘部分。
        // DynamicAuthenticationProvider（docs/archive/HISTORY.md #9）包一層：DB 設定的
        // AdAuthEnabled 開啟時走設定頁的 AD 設定，否則落到下面的 fallback。
        // §12：AD 驗證的唯一事實來源是設定頁——appsettings 的 Auth:Ldap:Domain 與
        // LdapAuthenticationProvider 已退役，"Ad"（含舊值 "Ldap"）的 fallback 改為
        // UnconfiguredAdAuthenticationProvider（記錄檔載明「AD 尚未設定，請以 serverAdmin 登入後設定」）。
        services.AddSingleton<IAuthenticationProvider>(sp =>
        {
            IAuthenticationProvider fallback = settings.Auth.Provider.ToLowerInvariant() switch
            {
                "ad" or "ldap" => new UnconfiguredAdAuthenticationProvider(),
                "stub" => new StubAuthenticationProvider(),
                _ => throw new InvalidOperationException(
                    $"未知的 Auth:Provider「{settings.Auth.Provider}」，可用值為 Ad 或 Stub。")
            };

            return SelectAuthenticationProvider(sp.GetRequiredService<ISystemSettingsStore>(), fallback, OperatingSystem.IsWindows);
        });

        // 內建 Cookie Authentication（docs/WEB-SPEC.md §6.1）：cookie 內是 Data Protection 加密簽章的票證，
        // 逐請求驗證（停用、工作階段版號、權限版本、24 小時絕對上限）在 CookieSessionEvents。
        services.AddAuthentication(SessionCookie.Scheme)
            .AddCookie(SessionCookie.Scheme, options =>
            {
                options.Cookie.Name = settings.Jwt.CookieName;
                // HttpOnly：前端 JS 讀不到；SameSite=Strict：跨站請求不帶，CSRF 的第一層防線
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                // 跟隨請求：http 與 https 都要能登入（Secure 旗標另認 X-Forwarded-Proto，見 CookieSessionEvents）。
                // Path 不設定：框架預設用請求的 PathBase，站台掛在 IIS 子 Application 時 cookie 路徑正確。
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.Cookie.IsEssential = true;
                // 閒置時限（設定鍵 Jwt:ExpireHours 沿用）＋ 滑動延長；連續登入的絕對上限見 SessionCookie.AbsoluteLifetime
                options.ExpireTimeSpan = settings.Jwt.EffectiveIdleTimeout;
                options.SlidingExpiration = true;
                options.EventsType = typeof(CookieSessionEvents);
                // 代理終止 TLS 時 IsHttps 為 false：Secure 旗標另認 X-Forwarded-Proto（寫入、續發、刪除都經這個管理員）
                options.CookieManager = new ForwardedSecureCookieManager();
            });
        // 時間一律取自注入的 TimeProvider（假時鐘測試要能撥動到期與絕對上限）
        services.AddOptions<CookieAuthenticationOptions>(SessionCookie.Scheme)
            .Configure<TimeProvider>((options, clock) => options.TimeProvider = clock);
        services.AddTransient<CookieSessionEvents>();
        services.AddSingleton<SessionPrincipalFactory>();
        services.AddSingleton<ISessionSigner, CookieSessionSigner>();
        services.AddSingleton<SessionVersionStore>(sp => new SessionVersionStore(
            sp.GetRequiredService<IUserStore>(),
            sp.GetRequiredService<StorageBackend>().Blob(SessionVersionStore.ServerAdminBlobKey),
            SessionVersionStore.CredentialStamp(settings.Auth.ServerAdmin.Account, settings.Auth.ServerAdmin.PasswordHash)));
        services.AddLogForesightDataProtection(settings.Storage.ResolveDataRoot());

        services.AddAuthorization(options =>
        {
            // **預設全部端點都要求已登入**，只有明確標註 [AllowAnonymous] 的例外（登入頁、登入 API）。
            // 反過來做（預設匿名、需要保護的才標 [Authorize]）的話，任何人新增 Controller 時
            // 忘了標註就是一個對外開放的端點——而且不會有任何錯誤提示，測試也照樣通過。
            // 安全的預設值要讓「漏掉」變成拒絕存取，不是變成公開。
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        return services;
    }

    /// <summary>
    /// 讓 DTO 的 DataAnnotations 驗證失敗也回統一信封（docs/WEB-SPEC.md §7.2）。
    ///
    /// [ApiController] 預設會把模型驗證失敗轉成 RFC 9110 的 ProblemDetails，
    /// 那個形狀與本專案的信封不同——前端 api.js 解析不到 error.message，
    /// 使用者看到的會是通用的「系統發生未預期的錯誤」，而不是
    /// 「請輸入來源比對字串」這種真正有用的欄位訊息。
    /// </summary>
    public static IServiceCollection AddEnvelopeModelValidation(this IServiceCollection services)
    {
        services.Configure<ApiBehaviorOptions>(options =>
        {
            // 不讓 MVC 把空本文的 4xx（415 媒體類型不符等）自動包成 ProblemDetails：
            // 前端只認信封，ProblemDetails 沒有 success／error，使用者只看得到通用文字。
            // 關掉後空本文交給 UseStatusCodePages 的 ApiStatusEnvelope 補成信封（B1）。
            options.SuppressMapClientErrors = true;
            options.InvalidModelStateResponseFactory = context =>
            {
                return new BadRequestObjectResult(
                    ApiResponse<object>.Fail(ApiErrorCodes.ValidationFailed, ValidationMessage(context.ModelState)));
            };
        });

        return services;
    }

    /// <summary>
    /// 模型驗證失敗給使用者看的訊息。JSON 本文解析失敗的錯誤（鍵是 <c>$</c> 開頭的 JSON 路徑）訊息是框架的英文原文，
    /// 含 CLR 型別名與位元組位置：一律換成固定中文並只指出欄位；此時本文參數的「為必填」是解析失敗的連帶結果，不另外列。
    /// 其餘（資料註記與中文化的繫結訊息）照原文回。
    /// </summary>
    internal static string ValidationMessage(Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary modelState)
    {
        var failed = modelState.Where(entry => entry.Value?.Errors.Count > 0).ToList();
        var jsonPaths = failed.Select(entry => entry.Key)
            .Where(key => key == "$" || key.StartsWith("$.", StringComparison.Ordinal) || key.StartsWith("$[", StringComparison.Ordinal))
            .ToList();
        if (jsonPaths.Count > 0)
        {
            var fields = jsonPaths.Where(path => path.Length > 2).Select(path => path[2..]).Distinct().Take(5).ToList();
            return fields.Count > 0
                ? $"請求內容格式不正確：「{string.Join("」、「", fields)}」的值不是預期的類型。"
                : "請求內容不是合法的 JSON。";
        }

        var messages = failed
            .SelectMany(entry => entry.Value!.Errors.Select(error => error.ErrorMessage))
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct()
            .ToList();
        // 各訊息自帶句號；多則以「；」串接時先去掉句尾句號再補回一個，避免「。；」
        return messages.Count switch
        {
            0 => "輸入內容不合格，請確認必填欄位與格式。",
            1 => messages[0],
            _ => string.Join("；", messages.Select(message => message.TrimEnd('。'))) + "。"
        };
    }

    /// <summary>業務層與資料存取層</summary>
    public static IServiceCollection AddLogForesightServices(this IServiceCollection services)
    {
        services.AddScoped<IAuditService, AuditService>();
        // 能力解析的單一事實來源（體檢 H1／H3）：登入、使用者詳細頁、指派前檢查共用同一份規則
        services.AddSingleton<UserCapabilityResolver>();   // 只依賴 singleton store；AdminReminderService（singleton）也要用
        services.AddSingleton<DirectoryVerifyGate>();   // 目錄服務驗證並行上限，跨請求共用
        services.AddScoped<IdentityService>();
        services.AddScoped<PrtgScopePurgeAuthorizationService>();
        services.AddScoped<IVisibilityService, VisibilityService>();
        services.AddScoped<UserAdminService>();
        services.AddScoped<HostAdminService>();
        services.AddScoped<INetiqHostService, NetiqHostService>();
        services.AddScoped<GroupAdminService>();
        services.AddScoped<UserGroupPreviewService>();
        services.AddScoped<IssueOwnerAdminService>();
        services.AddSingleton<IAiProbeService>(sp =>
        {
            var settings = sp.GetRequiredService<ISystemSettingsStore>();
            return new AiProbeService(settings, AiProbeService.CreateDefaultHttpClient(), requestGate: sp.GetRequiredService<IAiRequestGate>());
        });
        services.AddScoped<SetupReadinessService>();

        // Sentinel 名單改由 Web 維護（docs/archive/HISTORY.md 定案 1），讀寫都經 ISentinelStore
        services.AddSingleton<INetiqServerCatalog, NetiqServerCatalog>();
        services.AddScoped<SentinelAdminService>();

        // 全站系統設定（未處理等級門檻／AI 位址／補充留存天數）
        services.AddScoped<ISystemSettingsService, SystemSettingsService>();
        services.AddScoped<NetiqOptionsService>();

        // 版面的品牌三元素（docs/archive/FEEDBACK-10-PLAN.md §1）：主版面與登入頁伺服器端渲染時注入，
        // View 只看得到品牌欄位，不必碰整份設定或 Persistence 層
        services.AddScoped<IBrandProvider, BrandProvider>();

        // NetIQ 主動探索（§13，回饋第九輪）：**預設真連線**（SentinelRestDirectoryClient，走
        // SentinelClient 的網段範圍掃描，docs/NETIQ-API-REFERENCE.md §3.4）。離線示範資料改由
        // 「NetIQ 維護」頁的 NetiqOptions.UseOfflineDemoData 開關控制，且僅非 Production 生效——
        // 執行期解析（讀 DB 開關＋環境），不再由啟動時的 appsettings 決定。
        services.AddScoped<INetiqDirectoryClient>(sp =>
            UseStubNetiqClient(
                sp.GetRequiredService<IWebHostEnvironment>().IsProduction(),
                sp.GetRequiredService<NetiqOptionsStore>().Get().UseOfflineDemoData)
                ? new StubNetiqDirectoryClient()
                : new SentinelRestDirectoryClient(sp.GetRequiredService<NetiqOptionsStore>()));
        services.AddScoped<NetiqDiscoveryService>();

        // 全站 AI 閘道（docs/WEB-SPEC.md §9.10）：所有 AIService 實例共用一道，互動優先、
        // 背景上限＝排程設定的 AI 併發數（每次取許可時重讀，改設定即生效）
        services.AddSingleton<IAiRequestGate>(sp =>
            new AiRequestGate(() => sp.GetRequiredService<ScheduleOptionsStore>().Get().AiConcurrency));

        // AI 加值層（純加值、失敗靜默降級）。WebAiService 讀批次 appsettings 的 AI 位址、
        // 建互動情境的短逾時客戶端；Singleton 讓快取與 HttpClient 共用一份
        services.AddSingleton<IWebAiService, WebAiService>();
        services.AddScoped<AiInsightService>();
        services.AddScoped<IAiQuestionBriefer, FindQuestionBriefer>();

        // 操作說明書（回饋十五輪批次E）：內容編譯進組件、執行期間不變，Singleton＋Lazy 延後載入
        services.AddSingleton<HelpContentService>();
        services.AddScoped<IAiQuestionBriefer, ManualQuestionBriefer>();

        // 處理說明 AI 整理（回饋第 50 輪批次C-3）：節流窗口要全站共用，Singleton
        services.AddScoped<HandlingNoteAiService>();
        services.AddScoped<RuleDraftAiService>();
        services.AddSingleton<ManualAiThrottle>();
        services.AddSingleton<AutoAiThrottle>();

        // 詢問 AI：佇列全站一份（名額、排隊、結果保管），備料依問法各一個、在提問者的請求內執行
        services.AddSingleton<AiQuestionQueue>();
        services.AddScoped<IAiQuestionBriefer, RecordDetailAiBriefer>();
        services.AddScoped<IAiQuestionBriefer, WorkOrderAiBriefer>();
        services.AddScoped<IAiQuestionBriefer, DashboardQuestionBriefer>();
        services.AddScoped<IAiQuestionBriefer, ReportsQuestionBriefer>();
        services.AddScoped<IAiQuestionBriefer, RecordsQuestionBriefer>();

        // CSP 違規回報端點的節流：窗口要全站共用，Singleton
        services.AddSingleton<CspReportIpThrottle>();
        services.AddSingleton<CspReportDedupThrottle>();

        // 詢問 AI 現場取數（docs/archive/FEEDBACK-4-PLAN.md §5）：Singleton——併發旗標與 10 分鐘快取
        // 要全站共用同一份，不能隨請求範圍各自持有
        services.AddSingleton<ISentinelEventFetcher, SentinelEventFetchService>();

        // 風險 log 暫存優先、Sentinel 即時查詢 fallback
        services.AddScoped<RiskyEventLookupService>();

        // 查詢面：Repository 負責主機識別展開與可見範圍強制套用
        services.AddScoped<IRecordRepository, RecordRepository>();
        services.AddScoped<RecordListQueryService>();
        services.AddScoped<RecordDetailQueryService>();
        services.AddScoped<HostPrtgDetailService>();
        services.AddScoped<PrtgConflictQueryService>();
        // 問題排行的共用投影（P4）：儀表板與報表共用，兩頁數字必然一致
        services.AddScoped<IssueRankingBuilder>();
        // 該投影的短 TTL 跨請求快取（回饋二十七輪作業 F4）：builder 是 Scoped，
        // 快取必須是 Singleton 才跨得了請求（儀表板→報表切換時不必整套重算）
        services.AddSingleton<IssueRankingCache>(sp => new IssueRankingCache(sp.GetRequiredService<DataVersionStamp>()));
        services.AddSingleton<ICacheStatistics>(sp => sp.GetRequiredService<IssueRankingCache>());
        // 全域資料版本戳與整包回應快取（回饋三十五輪批次F）：兩者都是 Singleton
        // ——跨請求生效才有意義（同 IssueRankingCache 的理由）。
        services.AddSingleton<DataVersionStamp>();
        // 讀取側靜音排除條件（回饋第 47 輪批次 B-2a）：以 (版本戳, 今天) 快取一份，全站共用（與使用者無關）
        services.AddSingleton<IIssueExclusionSource>(sp => new IssueExclusionProvider(
            sp.GetRequiredService<IIssueOwnerStore>(),
            sp.GetRequiredService<DataVersionStamp>(),
            // 「今天」取自可替換時鐘（與交辦、靜音、觀察中的其他判斷同一個來源）
            () => sp.GetRequiredService<TimeProvider>().LocalToday()));
        services.AddSingleton<SummaryCache>();
        services.AddSingleton<ICacheStatistics>(sp => sp.GetRequiredService<SummaryCache>());
        // 「下一筆未處理」捷徑清單的跨請求快取（回饋四十五輪 B2）：同樣是 Singleton
        // ——它要吸收的正是「每次進詳情頁、每次批次儲存後」的重複詢問，跨請求才有意義。
        services.AddSingleton<NextUnhandledSequenceCache>();
        services.AddSingleton<ICacheStatistics>(sp => sp.GetRequiredService<NextUnhandledSequenceCache>());
        // 問題負責人可見範圍的跨請求快取（回饋四十五輪 B4）：Singleton 才跨得了請求，
        // 由 Scoped 的 VisibilityService 以可選相依取用；鍵含版本戳，授權變更不必等 TTL。
        services.AddSingleton<IssueOwnedHostIdsCache>();
        services.AddSingleton<ICacheStatistics>(sp => sp.GetRequiredService<IssueOwnedHostIdsCache>());
        // PRTG 裝置索引的跨請求快取（回饋四十五輪 B5）：Singleton 才跨得了請求
        // ——它要吸收的正是衝突清單「每翻一頁重讀裝置全表」的成本；
        // 刻意不綁版本戳（鏡像由夜間批次直接寫 DB，版本戳不會推進），新鮮度由 TTL 負責。
        services.AddSingleton<PrtgDeviceIndexCache>();
        services.AddSingleton<ICacheStatistics>(sp => sp.GetRequiredService<PrtgDeviceIndexCache>());
        // 批次載入處理狀態＋逐筆判定的共用骨架（回饋十九輪批次D）：
        // IssueHandlingRollupQuery／IssueTodoQuery 共用，避免各自重寫一份樣板碼。
        // OccurrenceStatusResolver 註冊為 Singleton（回饋十九輪批次H）——它自己的四個相依
        // （IHostStore／IIssueHandlingStore／IIssueCaseStore／ISystemSettingsStore）本來就全是
        // Singleton，往下調整生命週期沒有 captive dependency 疑慮；這樣批次H 的
        // MailIssueDigest（Singleton，見下方郵件通知區塊）才能直接注入它，重用同一套
        // 「批次撈 handling/case → 逐筆判定」邏輯，不必為 Singleton 情境另外複製一份判定規則。
        // 既有的 Scoped 呼叫端（DashboardService／ReportService 等）依賴 Singleton 服務永遠合法，
        // 不受影響。
        services.AddSingleton<OccurrenceStatusResolver>();
        services.AddScoped<IssueHandlingRollupQuery>();
        // 可行動快照的短 TTL 跨請求快取（回饋三十六輪批次B）：機制比照 IssueRankingCache
        services.AddSingleton<ActionableSnapshotCache>(sp => new ActionableSnapshotCache(sp.GetRequiredService<DataVersionStamp>()));
        services.AddSingleton<ICacheStatistics>(sp => sp.GetRequiredService<ActionableSnapshotCache>());
        services.AddScoped<IssueTodoQuery>();
        // 儀表板「待派工問題」卡取待派試跑用（§9.1）：委派指向 WorkOrderBoardService.GetGaps
        services.AddScoped<PendingDispatchGapsProvider>(sp => sp.GetRequiredService<WorkOrderBoardService>().GetGaps);
        // 只回計數的待派試跑（與 GetGaps 共用同一個 RunTrial）與其跨請求共用點
        services.AddScoped<PendingDispatchSummaryProvider>(sp => sp.GetRequiredService<WorkOrderBoardService>().GetGapCounts);
        services.AddScoped<PendingDispatchCountsService>();
        services.AddScoped<DashboardService>();
        services.AddScoped<ReportService>();
        services.AddScoped<ReportEffectivenessService>();
        services.AddScoped<ReportCategoryTrendService>();

        // 健康檢查（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §8.2 E5）：Singleton——它只讀 StorageBackend
        // 與 SchedulerRunState 兩個既有的行程內單例，沒有請求範圍狀態
        services.AddSingleton<ScheduleFreshnessService>();
        services.AddSingleton(sp => new LocalSecurityLogCheck(sp.GetRequiredService<IHostStore>(),
            sp.GetRequiredService<IAnalysisRecordQuery>(), sp.GetRequiredService<ScheduleOptionsStore>()));
        services.AddSingleton<HealthService>();

        // 寫入面：IssueCaseCoordinator 依賴的四個 store 全是 Singleton（docs/archive/FEEDBACK-4-PLAN.md §0），
        // 本身也可以是 Singleton——沒有請求範圍狀態
        services.AddSingleton<IssueCaseCoordinator>();

        // 交辦單協調器：相依的 store 與 IssueCaseCoordinator 皆為 Singleton，本身沒有請求範圍狀態
        services.AddSingleton<WorkOrderCoordinator>();

        // 處理狀態（原 HandlingService，依關注點拆為日層級／問題層級／查詢三個服務，
        // 共用 HandlingProgressCalculator 推導進度）
        services.AddScoped<HandlingProgressCalculator>();
        services.AddScoped<DayHandlingCommandService>();
        services.AddScoped<IssueHandlingCommandService>();

        // 交辦單命令 API：依篩選建單／追加／改派／拆單／取消／代為結案（經 RecordListQueryService 共用範圍解析）
        services.AddScoped<WorkOrderCommandService>();
        // 交辦單查詢 API：清單／詳情／成員／時間軸（逐單授權在服務內）
        services.AddScoped<WorkOrderQueryService>();
        // 手動派工人選（交辦／改派／日層級指派共用；能力與可見範圍沿用既有解析器）
        services.AddScoped<WorkOrderCandidateService>();
        services.AddScoped<WorkOrderBulkReassignService>();
        // 交辦單回覆（處理人本人；授權在服務內）
        services.AddScoped<WorkOrderReplyService>();
        // 撤回結案（處理人本人、當天；判定在 Core 的 WorkOrderUndoClosePlan）
        services.AddScoped<WorkOrderUndoCloseService>();
        // 交辦單負載看板／待派清單（派工試跑）／立即派工
        services.AddScoped<WorkOrderBoardService>();
        services.AddScoped<DismissedIssueService>();
        services.AddScoped<IssueHideSummaryService>();
        services.AddScoped<AdminTodoService>();
        // 風險日待辦的計算不依賴登入者：報表／儀表板與週報（Singleton）共用同一份
        services.AddSingleton<DayTodoCalculator>();
        services.AddScoped<HandlingHistoryQueryService>();

        services.AddScoped<PermissionChangeService>();
        services.AddScoped<AuditQueryService>();

        // 規則維護與執行監控
        services.AddScoped<RuleAdminService>();
        // 數值評估只讀已落盤資料（docs/PRTG-SPEC.md §9b），規則頁的磁碟趨勢試算與啟用檢查共用
        services.AddScoped(sp =>
        {
            var store = sp.GetRequiredService<EfPrtgStore>();
            var settings = sp.GetRequiredService<ISystemSettingsStore>().Get();
            var semanticOverrides = PrtgSensorTypeCategoryMap.ParseSemanticOverrides(settings.PrtgSensorTypeCategoryOverrides);
            return new PrtgValueAssessment(store, semanticOverrides);
        });
        services.AddScoped<RunMonitorService>();

        // 排程作業診斷匯出的內容組裝（第 63 輪批次 C）：Scoped（依賴 Scoped 的 RunMonitorService）；
        // 遮罩器每次匯出由工廠建新實例（代號只在單一檔案內穩定），字典來源讀取失敗在建立時就中止
        services.AddScoped<IRunExportService>(sp => new RunExportService(
            sp.GetRequiredService<BatchRunStore>(),
            sp.GetRequiredService<RunMonitorService>(),
            sp.GetRequiredService<ISystemSettingsStore>(),
            sp.GetRequiredService<ScheduleOptionsStore>(),
            sp.GetRequiredService<IHostStore>(),
            sp.GetRequiredService<IAnalysisRecordQuery>(),
            () => sp.GetRequiredService<RunExportDeidentifierFactory>().Create(),
            sqliteHeap: sp.GetRequiredService<StorageBackend>().TryReadSqliteHeap,
            upgradeMechanisms: sp.GetRequiredService<UpgradeMechanismRegistry>(),
            dashboardTimings: sp.GetRequiredService<DashboardBodyTimings>(),
            valueGapFill: sp.GetRequiredService<PrtgValueGapFillStatusProvider>(),
            siteContinuity: new SiteContinuityStore(sp.GetRequiredService<StorageBackend>().Blob(SiteContinuityStore.BlobKey)),
            snapshotHours: (now, hours) => sp.GetRequiredService<PrtgSnapshotHostedService>().Diagnostics.ReadRecent(now, hours)));

        // 升級期機制完成狀態登錄表（診斷匯出用，無狀態、只讀既有狀態 API）與儀表板摘要分段耗時統計（行程內、固定段數）
        services.AddSingleton<UpgradeMechanismRegistry>(sp => UpgradeMechanismRegistry.ForSite(
            sp.GetRequiredService<StorageBackend>(),
            sp.GetRequiredService<TopIssueBackfiller>(),
            sp.GetRequiredService<WorkOrderBackfiller>(),
            sp.GetRequiredService<DailyRecordBackfiller>(),
            () => sp.GetRequiredService<IssueFirstSeenSeedHostedService>().Progress));
        services.AddSingleton<DashboardBodyTimings>();

        // 郵件通知（回饋十五輪批次D）：Singleton——SchedulerHostedService 是 Singleton 背景服務，
        // 直接建構子注入而非每次觸發解析 Scope，MailNotificationService 的相依（Store 們）
        // 本來就全是 Singleton，沒有 captive dependency 疑慮。
        services.AddSingleton<ISmtpMailSender, SystemNetSmtpMailSender>();
        services.AddSingleton<MailIssueDigest>(sp => new MailIssueDigest(
            sp.GetRequiredService<IIssueAggregateQuery>(),
            sp.GetRequiredService<OccurrenceStatusResolver>(),
            sp.GetRequiredService<ISystemSettingsStore>(),
            sp.GetRequiredService<IIssueExclusionSource>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<MailNotificationService>();
        // 管理者提醒彙整（C-2）：夜間派工結束後入列、交辦總覽讀同一個彙整函式
        services.AddSingleton<AdminReminderService>();
        services.AddSingleton(sp => new PrtgMonitoringPolicyStore(
            sp.GetRequiredService<StorageBackend>().Blob(PrtgMonitoringPolicyStore.BlobKey)));

        // 派工候選人快照：Singleton，相依全是 Singleton store（能力／可見範圍規則留在 Web，Core 只吃快照）
        services.AddSingleton<IDispatchCandidateSource, DispatchCandidateSource>();
        // 派工就緒檢查與主機群組「看得到的派工池群組」：重用候選人快照與既有判定，不另寫規則
        services.AddSingleton<DispatchReadinessService>();

        // 排程引擎（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.3）：SchedulerRunState 是行程內單例狀態
        // （執行中/觸發來源/最新進度，供狀態與停止 API 讀取）；SchedulerHostedService 本身也註冊
        // 為單例並讓 IHostedService 直接引用同一個實例——ScheduleController 需要呼叫它的
        // TriggerRunAsync（手動觸發），不能只當背景服務、必須也能被其他地方解析取得。
        // AnalysisOrchestrator／NamedMutexGate 皆無狀態依賴，改由 DI 注入而非各自 new——
        // 讓 SchedulerHostedService 的執行路徑可用測試替身注入驗證。
        services.AddSingleton<INetiqHostDayTimingCollector, NetiqHostDayTimingCollector>();
        services.AddSingleton<AnalysisOrchestrator>(sp => new AnalysisOrchestrator(
            sp.GetRequiredService<IDispatchCandidateSource>(),
            sp.GetRequiredService<IAiRequestGate>(),
            () => { sp.GetRequiredService<PermissionVersionStamp>().Bump(); },
            sp.GetRequiredService<INetiqHostDayTimingCollector>()));
        services.AddSingleton<NamedMutexGate>();
        services.AddSingleton<SchedulerRunState>();
        // 背景回填共用節流閘：同一時間最多一支背景回填，取數排程執行中時每 30 秒檢查一次再讓路
        services.AddSingleton(sp => new BackgroundWorkGate(sp.GetRequiredService<SchedulerRunState>(), TimeSpan.FromSeconds(30)));
        services.AddSingleton<HostDayWorkflowRecoveryHostedService>(sp => new HostDayWorkflowRecoveryHostedService(
            sp.GetRequiredService<IAnalysisRecordQuery>(),
            sp.GetRequiredService<StorageBackend>(),
            sp.GetRequiredService<ISystemSettingsStore>(),
            sp.GetRequiredService<IWebAiService>(),
            sp.GetRequiredService<HostDayWorkflowService>(),
            sp.GetRequiredService<IAiRequestGate>(),
            sp.GetRequiredService<BackgroundWorkGate>()));
        services.AddHostedService(sp => sp.GetRequiredService<HostDayWorkflowRecoveryHostedService>());
        services.AddSingleton<SchedulerHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<SchedulerHostedService>());

        // AI 分析獨立排程（批次D2）：常駐輪詢，自成一個併發 1 的 gate（AiAnalysisRunState），
        // 刻意不與取數排程互斥。AiAnalysisHostedService 註冊為單例並註冊為 HostedService。
        services.AddSingleton<AiAnalysisRunState>();
        services.AddSingleton<AiAnalysisHostedService>(sp =>
        {
            var optionsStore = sp.GetRequiredService<ScheduleOptionsStore>();
            var schedulerRunState = sp.GetRequiredService<SchedulerRunState>();
            var aiRunState = sp.GetRequiredService<AiAnalysisRunState>();
            var recordQuery = sp.GetRequiredService<IAnalysisRecordQuery>();
            var storageBackend = sp.GetRequiredService<StorageBackend>();
            var systemSettingsStore = sp.GetRequiredService<ISystemSettingsStore>();
            var suppressionStore = sp.GetRequiredService<ISuppressionStore>();
            var lifetime = sp.GetRequiredService<IHostApplicationLifetime>();

            return new AiAnalysisHostedService(
                optionsStore,
                schedulerRunState,
                aiRunState,
                recordQuery,
                storageBackend,
                systemSettingsStore,
                sp.GetRequiredService<DataVersionStamp>(),
                sp.GetRequiredService<BatchRunStore>(),
                sp.GetRequiredService<DailyRecordBackfiller>(),
                sp.GetRequiredService<IWebAiService>(),
                sp.GetRequiredService<IAiRequestGate>(),
                suppressionStore,
                aiService: null,
                lifetime: lifetime,
                workflow: sp.GetRequiredService<HostDayWorkflowService>());
        });
        services.AddHostedService(sp => sp.GetRequiredService<AiAnalysisHostedService>());

        // 處理狀態自 blob 搬進真表（docs/archive/SCALE-FIX-PLAN-2026-08-06.md §三）：
        // 同樣不能掛在啟動路徑上，且搬完之前由 MigrationGateMiddleware 擋住寫入。
        // **註冊在回填之前**——遷移未完成時處理狀態是唯讀的，要優先解除
        services.AddHostedService<HandlingMigrationHostedService>();
        services.AddHostedService<PermissionChangeMigrationHostedService>();

        // 既有 export\ 報告檔搬進 lf_reports（一次性）。不需要寫入閘門——報告只由夜間分析寫入，
        // 遷移逐筆比對自然鍵補缺、遇到已存在就跳過，兩邊同時進行也不會互相覆蓋。
        services.AddHostedService<ReportFileMigrationHostedService>();

        // lf_top_issues 聚合欄的背景回填（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P4）：
        // 掛在啟動路徑上會讓 Windows 服務啟動逾時（§8.2 E3），所以走背景服務
        services.AddHostedService<TopIssueBackfillHostedService>();
        services.AddHostedService<WorkOrderBackfillHostedService>();
        // 案件逐日同步：列數超過就地門檻的案件意圖由背景分批展開
        services.AddHostedService<CaseDaySyncHostedService>();
        services.AddSingleton<IssueFirstSeenSeedHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<IssueFirstSeenSeedHostedService>());

        // lf_daily_records 抽出欄的背景回填（回饋十九輪批次B），骨架與時機同上
        services.AddSingleton<DailyRecordBackfiller>(sp => sp.GetRequiredService<StorageBackend>().DailyRecordBackfiller());
        services.AddHostedService<DailyRecordBackfillHostedService>();
        services.AddHostedService<PrtgRiskReviewHostedService>();

        // NetIQ API 診斷（probe，docs/archive/WEB-SCHEDULER-PLAN.md §1.4.11）：狀態單例本身就是
        // 併發 1 的 gate，刻意與上面的 SchedulerRunState 分開——不與排程/手動分析共用
        services.AddSingleton<NetiqProbeRunState>();
        services.AddSingleton<NetiqProbeService>();

        // PRTG API 探測（probe，PRTG 第 1 輪批次B-3）：狀態單例與背景執行入口
        services.AddSingleton<PrtgProbeRunState>();
        services.AddSingleton<PrtgProbeService>();

        // PRTG 歷史回填（PRTG 第 1 輪批次E）：狀態單例與背景執行入口
        services.AddSingleton<PrtgBackfillRunState>();
        // Web 端位址解析器全站單例（成功快取 5 分鐘、查無 60 秒、逾時不快取；同步結構與對應開始時清空）
        services.AddSingleton<PrtgAddressResolver>();
        services.AddSingleton<IPrtgAddressResolver>(sp => sp.GetRequiredService<PrtgAddressResolver>());
        services.AddSingleton<PrtgBackfillService>();

        // PRTG 同步結構與對應（docs/PRTG-SPEC.md §5a）：狀態單例、上次結果的持久化 store 與背景執行入口。
        // 上次結果存 blob 而不是只留在記憶體——站台重啟後畫面仍要說得出上次同步是什麼時候。
        services.AddSingleton<PrtgStructureSyncRunState>();
        services.AddSingleton(sp => new PrtgStructureSyncStatusStore(
            sp.GetRequiredService<StorageBackend>().Blob(PrtgStructureSyncStatusStore.BlobKey)));
        services.AddSingleton<PrtgStructureSyncService>();
        services.AddSingleton<IPrtgManualWorkGate, PrtgManualWorkGate>();

        // PRTG 數值快照背景服務（docs/PRTG-SPEC.md §3b）：定時對 PRTG 取即時快照並聚合寫入 lf_prtg_values
        services.AddSingleton(sp =>
        {
            var snapshotService = new PrtgSnapshotHostedService(
                sp.GetRequiredService<ISystemSettingsStore>(),
                sp.GetRequiredService<StorageBackend>(),
                sp.GetRequiredService<SchedulerRunState>(),
                sp.GetRequiredService<PrtgStructureSyncService>(),
                sp.GetRequiredService<PrtgBackfillService>(),
                sp.GetRequiredService<IHostStore>(),
                sp.GetRequiredService<ISentinelStore>(),
                sp.GetRequiredService<PrtgProbeRunState>(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                TimeSpan.FromSeconds(60));
            // 背景自動封存待寫檔時的稽核（帳號記為 (system)）；寫入失敗不影響採集。
            var auditStore = sp.GetRequiredService<AuditLogStore>();
            snapshotService.SystemAudit = (action, summary, detail) => auditStore.Append(new AuditEntry
            {
                OccurredAt = DateTime.Now,
                Account = AuditActions.SystemAccount,
                Action = action,
                TargetKind = "prtg_snapshot_journal",
                TargetId = "database-mismatch",
                Summary = summary,
                DetailJson = detail == null ? null : System.Text.Json.JsonSerializer.Serialize(detail),
                Result = AuditResult.Ok
            });
            return snapshotService;
        });
        services.AddHostedService(sp => sp.GetRequiredService<PrtgSnapshotHostedService>());

        // PRTG 數值缺口補抓常駐服務（docs/PRTG-SPEC.md §3d）：每分鐘最多一個 historicdata 請求；
        // 與快照服務共用互斥判定（PrtgRequestExclusion）與 PRTG 請求配額，狀態物件給維護頁與診斷匯出讀。
        services.AddSingleton(sp => new PrtgRequestExclusion(
            sp.GetRequiredService<SchedulerRunState>(),
            sp.GetRequiredService<PrtgStructureSyncService>(),
            sp.GetRequiredService<PrtgBackfillService>(),
            sp.GetRequiredService<PrtgProbeRunState>()));
        services.AddSingleton<PrtgValueGapFillState>();
        services.AddSingleton(sp => new PrtgValueGapFillHostedService(
            sp.GetRequiredService<ISystemSettingsStore>(),
            sp.GetRequiredService<StorageBackend>(),
            sp.GetRequiredService<ISentinelStore>(),
            sp.GetRequiredService<PrtgRequestExclusion>(),
            sp.GetRequiredService<PrtgValueGapFillState>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService(sp => sp.GetRequiredService<PrtgValueGapFillHostedService>());
        // 維護頁鏡像狀態與診斷匯出共用的補抓狀態組裝（狀態快照＋近 24 小時紀錄計數）
        services.AddSingleton<PrtgValueGapFillStatusProvider>();

        // 「重算今天的 PRTG 對應」的共用入口（docs/PRTG-SPEC.md §4）：
        // 人工對應／IP 排除／主機主檔變更三條路徑共用同一份實作
        services.AddSingleton<IPrtgHostMapRefresher>(sp => new PrtgHostMapRefresher(
            sp.GetRequiredService<ISystemSettingsStore>(),
            sp.GetRequiredService<IPrtgAddressResolver>(),
            sp.GetService<StorageBackend>()));

        // CSV 匯入：每種類型一個 ICsvImporter 實作，ImportService 依 Kind 解析。
        // **§2a（回饋第十一輪）起只剩負責人一種**——使用者／主機／群組授權三種已退役
        // （主機主要來源是 NetIQ 掃描匯入，其餘動線見 docs/archive/FEEDBACK-11-PLAN.md §2a 對照表）。
        // 未註冊的 Kind 由 ImportService.Resolve 回「不支援的匯入類型」，舊網址打進來不會 500。
        services.AddScoped<ICsvImporter, OwnerCsvImporter>();
        services.AddScoped<ImportService>();

        // 校準狀態判定與數值匯出（docs/archive/FEEDBACK-37-PLAN.md 批次A）：走 StorageBackend 的工廠方法，
        // 與其他 store 同一慣例——不要以反射取它的私有連線工廠（欄位改名不會編譯失敗，
        // 只會在執行時炸）
        services.AddScoped<CalibrationService>(sp =>
        {
            var calibration = sp.GetRequiredService<StorageBackend>().CalibrationService(
                sp.GetRequiredService<IIssueAggregateQuery>(),
                sp.GetRequiredService<ISystemSettingsStore>(),
                sp.GetRequiredService<IKnownIssueRuleStore>());
            // 值型基線匯出補快照狀態四欄：Core 不認識 Web 的快照服務，這裡接一個讀取點
            var snapshot = sp.GetService<PrtgSnapshotHostedService>();
            var settingsStore = sp.GetRequiredService<ISystemSettingsStore>();
            if (snapshot != null)
            {
                var siteContinuity = new SiteContinuityStore(sp.GetRequiredService<StorageBackend>().Blob(SiteContinuityStore.BlobKey));
                var clock = sp.GetRequiredService<TimeProvider>();
                calibration.SnapshotStateProvider = () =>
                {
                    var status = snapshot.GetStatus();
                    var settingsNow = settingsStore.Get();
                    var strategyInterval = PrtgFetchStrategy.Profile(settingsNow.PrtgFetchStrategy).SnapshotIntervalMinutes;
                    var now = clock.LocalNow();
                    var recent48 = snapshot.Diagnostics.ReadRecent(now, 48);
                    // 取樣不足與健康頁同一計數（近 24 個完整小時）；帶出的是不足小時數這個事實，
                    // 不看是否達警示門檻，也不因快照停止或逾時而歸零（那時正是不足最多的時候）
                    var (lowHours, lowReason) = settingsNow.PrtgEnabled
                        ? PrtgSnapshotAlert.LowSamplingSummary(settingsNow.PrtgFetchStrategy, recent48.TakeLast(24).ToList(),
                            snapshot.Diagnostics.FirstRecordedHour())
                        : (0, null);
                    // 站台連續性與快照無關：讀不到只讓這一欄成為「—」，不連帶讓快照四欄退回預設值
                    int? downtime7d;
                    try { downtime7d = SiteContinuity.DowntimeMinutes(siteContinuity.GetState().Events, now, TimeSpan.FromDays(7)); }
                    catch (Exception ex)
                    {
                        NLog.LogManager.GetLogger(nameof(SiteContinuityStore)).Warn(ex, "校準匯出讀取站台連續性紀錄失敗");
                        downtime7d = null;
                    }
                    return new CalibrationSnapshotState(status.LastSuccessAt, status.ConsecutiveFailures,
                        // 待寫檔停止碼優先；沒有停止時帶目前的跳過原因（未啟用、連線設定不齊、讓出給同步或回填等）
                        status.JournalStopCode ?? status.LastSkipReason, status.IntervalMinutes > strategyInterval,
                        lowHours, lowReason,
                        HealthService.ProcessStartedAt, downtime7d,
                        recent48.Select(h => new CalibrationSnapshotHour(h.Hour, h.Targets, h.Attempts, h.Successes, h.Skips,
                            h.ReasonCodes, h.Recorded)).ToList());
                };
            }
            return calibration;
        });

        return services;
    }

    /// <summary>
    /// NetIQ 主動探索要不要用 Stub（§13）：僅「非 Production 且開關開啟」才用離線示範資料，
    /// Production 一律真連線（假資料不得上正式）。抽成純函數方便單獨測試邊界，不必起完整 DI 容器。
    /// </summary>
    internal static bool UseStubNetiqClient(bool isProduction, bool useOfflineDemoData) =>
        !isProduction && useOfflineDemoData;
}
