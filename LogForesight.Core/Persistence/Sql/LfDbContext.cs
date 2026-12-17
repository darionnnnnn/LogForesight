using System.Diagnostics;
using System.Runtime.CompilerServices;
using LogForesight.Core.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace LogForesight.Core.Persistence.Sql;

/// <summary>
/// SQL 後端的 EF Core 內容（docs/DB-SPEC.md、docs/archive/HISTORY.md「2026-07-23」段 §4）。
///
/// 設計取捨（第一版，可驗證可增量）：每筆分析紀錄存成
///   - 一列 <see cref="DailyRecordRow"/>：抽出可過濾/排序的欄（host_id、host_name、
///     record_date、risk_level、weekly_checkup_date）＋整筆紀錄的 JSON（round-trip 保真）；
///   - 多列 <see cref="TopIssueRow"/> 子表：抽出問題層級的過濾維度
///     （category、event_id、source_name、severity_rank），供跨主機/類別查詢在 DB 端預篩。
/// 讀取一律反序列化 JSON（round-trip 保真）；過濾靠抽出的欄與子表（效能）。
/// 完整正規化（alerts/categories/deep_dives 各自成表）留待特定查詢需要時再加，不影響此設計正確性。
///
/// LINQ 保持 provider 中立：正式環境 SqlServer、測試 SQLite 跑同一組合約測試。
/// </summary>
public class LfDbContext : DbContext
{
    private static readonly ValueConverter<DateTimeOffset, long> UtcTicksConverter = new(
        value => value.UtcDateTime.Ticks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    public LfDbContext(DbContextOptions<LfDbContext> options) : base(options) { }

    /// <summary>
    /// 參數化集合（<c>ids.Contains(x)</c>）一律翻成單一 JSON 參數（SQL Server 的 OPENJSON、SQLite 的 json_each）。
    /// EF Core 10 起預設改成每個元素一個參數；SQL Server 單一指令最多 2,100 個參數，
    /// 而本專案有數千個 id 的清單查詢——SQLite 的上限高得多，測試環境看不到，正式機才會擲例外。
    /// 放在這裡而不是各個 UseSqlite／UseSqlServer 呼叫點：正式後端與上百個測試建立點都經過同一個內容類別，
    /// 測試才會量到與正式機相同的 SQL。
    /// </summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        var relational = optionsBuilder.Options.Extensions
            .OfType<Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension>()
            .FirstOrDefault();
        if (relational is null || relational.ParameterizedCollectionMode == ParameterTranslationMode.Parameter) return;
        ((Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsBuilderInfrastructure)optionsBuilder)
            .AddOrUpdateExtension(relational.WithUseParameterizedCollectionMode(ParameterTranslationMode.Parameter));
    }

    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>
    /// 各實體型別的字串長度上限欄位清單，以 EF 的 <see cref="IEntityType"/> 為鍵（弱參考：模型被回收時條目自動消失；
    /// 型別數量固定，不隨資料成長）。鍵欄／索引欄由模型的鍵、索引與外鍵定義推導，不手寫清單。
    /// </summary>
    private static readonly ConditionalWeakTable<IEntityType, StringColumn[]> StringColumnPlans = new();

    private sealed record StringColumn(string Name, int MaxLength, bool IsKeyOrIndex);

    private static StringColumn[] PlanFor(IEntityType entityType) => StringColumnPlans.GetValue(entityType, static et =>
        et.GetProperties()
            .Where(p => p.ClrType == typeof(string) && p.GetMaxLength() is not null)
            .Select(p => new StringColumn(p.Name, p.GetMaxLength()!.Value,
                p.IsKey() || p.IsIndex() || p.IsForeignKey()))
            .ToArray());

    /// <summary>
    /// 寫入前的單一處理點：推進每日紀錄的寫入版本，並依模型的 <c>HasMaxLength</c> 處理字串欄位。
    /// 非鍵欄超長就截斷（代理對安全，<see cref="TextTruncation.SafeCut"/>）；鍵欄與索引欄超長不能截斷
    /// （截斷會與別的鍵撞號或永遠對不上），該筆改為 Detached 不寫入，其餘筆照常寫入。
    /// SQL Server 超長字串會讓整批寫入擲截斷例外、SQLite 卻靜默通過，這裡讓兩個後端行為一致。
    /// Added 處理全部欄位，Modified 只處理實際被修改的欄位；不產生額外的資料庫指令。
    /// 注意：新增列的鍵／索引字串欄超長時該列被略過（Detached）、不會取得自增主鍵（維持 0），
    /// 呼叫端若依該列的自增主鍵寫子列會拿到 0；新增外部來源（PRTG、NetIQ…）的索引字串欄時要先想過這條路徑。
    /// </summary>
    private void PrepareForSave()
    {
        ChangeTracker.DetectChanges();
        var autoDetect = ChangeTracker.AutoDetectChangesEnabled;
        List<(EntityEntry Entry, string Column, int Length, int Max)>? skipped = null;
        try
        {
            // 已手動 DetectChanges；迴圈內不要讓 Entries() 再掃一次。
            ChangeTracker.AutoDetectChangesEnabled = false;
            foreach (var entry in ChangeTracker.Entries())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;

                if (entry.State == EntityState.Modified && entry.Entity is DailyRecordRow daily)
                    daily.WriteRevision = checked(entry.OriginalValues.GetValue<long>(nameof(DailyRecordRow.WriteRevision)) + 1);

                // 去重鍵雜湊欄：所有寫入路徑（append／upsert／遷移）都經 SaveChanges，在這一處統一補，不會漏
                if (entry.Entity is PermissionChangeRow permRow &&
                    (entry.State == EntityState.Added || entry.Property(nameof(PermissionChangeRow.DedupeKey)).IsModified))
                {
                    entry.Property(nameof(PermissionChangeRow.DedupeKeyHash)).CurrentValue =
                        PermissionChangeDedupeHash.Of(permRow.DedupeKey);
                }

                foreach (var col in PlanFor(entry.Metadata))
                {
                    var prop = entry.Property(col.Name);
                    if (entry.State == EntityState.Modified && !prop.IsModified) continue;
                    if (prop.CurrentValue is not string text || text.Length <= col.MaxLength) continue;

                    if (!col.IsKeyOrIndex)
                    {
                        prop.CurrentValue = TextTruncation.SafeCut(text, col.MaxLength);
                        continue;
                    }
                    (skipped ??= new()).Add((entry, col.Name, text.Length, col.MaxLength));
                    break;
                }
            }
        }
        finally
        {
            ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        }

        if (skipped is null) return;
        foreach (var (entry, _, _, _) in skipped) entry.State = EntityState.Detached;
        LogSkipped(skipped.Select(x => (x.Entry.Metadata.ClrType.Name, x.Column, x.Length, x.Max)));
    }

    private void LogSkipped(IEnumerable<(string Entity, string Column, int Length, int Max)> skipped)
    {
        foreach (var g in skipped.GroupBy(x => (x.Entity, x.Column)))
            Log.Warn("資料庫寫入略過 {Count} 筆：{Entity}.{Column} 是鍵／索引欄，長度（最長 {Length}）超過上限 {Max}，截斷會與其他鍵撞號，該筆不寫入",
                g.Count(), g.Key.Entity, g.Key.Column, g.Max(x => x.Length), g.First().Max);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        PrepareForSave();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrepareForSave();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    public DbSet<DailyRecordRow> DailyRecords => Set<DailyRecordRow>();
    public DbSet<TopIssueRow> TopIssues => Set<TopIssueRow>();

    /// <summary>風險 log 暫存（docs/archive/WEB-SCHEDULER-PLAN.md §2，↔ lf_risky_events）</summary>
    public DbSet<RiskyEventRow> RiskyEvents => Set<RiskyEventRow>();

    /// <summary>webdata 各 store 的整份 JSON 內容（一個 key 一列，↔ EfJsonBlobStore）</summary>
    public DbSet<BlobRow> Blobs => Set<BlobRow>();

    /// <summary>append-only 逐行 JSONL（稽核/執行/匯入/處理歷程，↔ EfJsonLogStore）</summary>
    public DbSet<LogLineRow> LogLines => Set<LogLineRow>();

    // ── 處理狀態三表（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P3／根因 B）──────────────
    //
    // 這三份資料原本各是一個整份 JSON blob（lf_blobs 的一列）。它們與 hosts／users 的差別在於
    // **會隨「主機數 × 天數」成長**：6000 台 × 90 天下 issue_handling 約 324 萬列，
    // 序列化後的 C# string 逼近 .NET 的 2 GB 單一物件上限（實測見規劃 §8.5.1，
    // 100 萬列時單次標記已需 6.8 秒、配置 2.4 GB）——那是硬失敗而不是線性劣化。
    //
    // hosts／users／groups 這類「隨組織規模成長」的資料維持 blob（數千筆上限內），
    // 這一刀刻意只切會隨天數成長的三份。

    /// <summary>問題層級處理狀態（↔ lf_issue_handling，原 blob key=issue_handling）</summary>
    public DbSet<IssueHandlingRow> IssueHandlings => Set<IssueHandlingRow>();

    /// <summary>問題案件（↔ lf_issue_cases，原 blob key=issue_cases）</summary>
    public DbSet<IssueCaseRow> IssueCases => Set<IssueCaseRow>();

    /// <summary>交辦單（↔ lf_work_orders）：一個問題 × 一組主機 × 一位處理人，成員為案件</summary>
    public DbSet<WorkOrderRow> WorkOrders => Set<WorkOrderRow>();

    /// <summary>交辦單異動事件（↔ lf_work_order_events，append-only）</summary>
    public DbSet<WorkOrderEventRow> WorkOrderEvents => Set<WorkOrderEventRow>();

    /// <summary>日層級處理狀態快照（↔ lf_record_handling，原 blob key=record_handling）</summary>
    public DbSet<RecordHandlingRow> RecordHandlings => Set<RecordHandlingRow>();

    /// <summary>問題的機房首見日（↔ lf_issue_first_seen，回饋十九輪批次B）：不受查詢期間截斷，
    /// 也不受（未來的）保留期修剪——見 <see cref="IssueFirstSeenRow"/> 類別註解。</summary>
    public DbSet<IssueFirstSeenRow> IssueFirstSeen => Set<IssueFirstSeenRow>();

    /// <summary>權限異動檢核（↔ lf_permission_changes，含確認狀態）</summary>
    public DbSet<PermissionChangeRow> PermissionChanges => Set<PermissionChangeRow>();

    /// <summary>報告全文（↔ lf_reports，風險／週檢／權限異動三種）</summary>
    public DbSet<ReportRow> Reports => Set<ReportRow>();

    /// <summary>PRTG 裝置鏡像（↔ lf_prtg_devices）</summary>
    public DbSet<PrtgDeviceRow> PrtgDevices => Set<PrtgDeviceRow>();

    /// <summary>PRTG 感測器鏡像（↔ lf_prtg_sensors）</summary>
    public DbSet<PrtgSensorRow> PrtgSensors => Set<PrtgSensorRow>();

    /// <summary>PRTG 狀態變更與訊息（↔ lf_prtg_state_changes）</summary>
    public DbSet<PrtgStateChangeRow> PrtgStateChanges => Set<PrtgStateChangeRow>();

    /// <summary>PRTG 每小時聚合數值（↔ lf_prtg_values）</summary>
    public DbSet<PrtgValueRow> PrtgValues => Set<PrtgValueRow>();

    /// <summary>快照 sampled 批次提交識別，與值列在同一交易寫入。</summary>
    public DbSet<PrtgSampledBatchRow> PrtgSampledBatches => Set<PrtgSampledBatchRow>();

    /// <summary>PRTG 數值補抓的詢問紀錄（↔ lf_prtg_value_fill_attempts；本站台的作業狀態，不進診斷資料傳輸）</summary>
    public DbSet<PrtgValueFillAttemptRow> PrtgValueFillAttempts => Set<PrtgValueFillAttemptRow>();

    /// <summary>PRTG 主機按日映射（↔ lf_prtg_host_map）</summary>
    public DbSet<PrtgHostMapRow> PrtgHostMaps => Set<PrtgHostMapRow>();

    /// <summary>PRTG 人工主機對應（↔ lf_prtg_manual_map）</summary>
    public DbSet<PrtgManualMapRow> PrtgManualMaps => Set<PrtgManualMapRow>();

    /// <summary>PRTG IP 排除清單（↔ lf_prtg_ip_excludes）</summary>
    public DbSet<PrtgIpExcludeRow> PrtgIpExcludes => Set<PrtgIpExcludeRow>();
    public DbSet<PrtgTransferSessionRow> PrtgTransferSessions => Set<PrtgTransferSessionRow>();
    public DbSet<PrtgTransferChunkRow> PrtgTransferChunks => Set<PrtgTransferChunkRow>();

    /// <summary>PRTG scope purge accepted jobs: singleton active-owner slot plus durable batch progress.</summary>
    public DbSet<PrtgScopePurgeJobRow> PrtgScopePurgeJobs => Set<PrtgScopePurgeJobRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var isSqlite = Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;
        b.Entity<BlobRow>(e =>
        {
            e.ToTable("lf_blobs");
            e.HasKey(x => x.BlobKey);
            e.Property(x => x.BlobKey).HasColumnName("blob_key").HasMaxLength(100);
            e.Property(x => x.Content).HasColumnName("content");
            e.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
            // 樂觀鎖：UpdatedAt 當並發權杖。EfJsonBlobStore.Mutate 是「讀→改→寫」，
            // 沒有這個標記的話兩個行程各自讀到舊內容、後寫的整份蓋掉先寫的（更新遺失）——
            // 這正是 JSONL 檔案時代跨程序鎖檔要防的事故，換 DB 後要用資料庫的機制補上。
            // SaveChanges 時 EF 會在 WHERE 子句帶上原始讀到的值，被別人搶先改過就撞
            // DbUpdateConcurrencyException（繼承自 DbUpdateException，既有重試迴圈已涵蓋）。
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsConcurrencyToken();
        });

        b.Entity<LogLineRow>(e =>
        {
            e.ToTable("lf_log_lines");
            e.HasKey(x => x.Seq);
            e.Property(x => x.Seq).HasColumnName("seq").ValueGeneratedOnAdd();
            e.Property(x => x.LogKey).HasColumnName("log_key").HasMaxLength(100);
            e.Property(x => x.Line).HasColumnName("line");
            // 既存資料庫在本欄新增前已有的列一律為 NULL——SchemaUpgrader 負責幫既有 DB 補這一欄，
            // 新 DB 則由 EnsureCreated 直接建好，兩條路徑最終 schema 相同
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.LogKey, x.Seq });
            e.HasIndex(x => new { x.LogKey, x.CreatedAt }).HasDatabaseName("IX_lf_log_lines_log_key_created_at");
        });

        b.Entity<DailyRecordRow>(e =>
        {
            e.ToTable("lf_daily_records");
            e.HasKey(x => x.RecordId);
            e.Property(x => x.RecordId).HasColumnName("record_id").ValueGeneratedOnAdd();
            e.Property(x => x.HostId).HasColumnName("host_id");
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.RecordDate).HasColumnName("record_date");
            e.Property(x => x.RiskLevel).HasColumnName("risk_level").HasMaxLength(10);
            // 抽出的排序鍵（docs/archive/HISTORY.md P1-2）：問題查詢頁清單排序依
            // 「風險等級→有無關聯訊號→日期」，前者已有 RiskLevel 欄可下推，這欄補上後者——
            // 否則「有無關聯訊號」只存在 ContentJson 裡，逼得分頁查詢必須整批撈回記憶體才能排序。
            // 舊資料（本欄新增前寫入的列）預設 false，下次批次重新分析同一天會自然更新為正確值；
            // 短期內排序稍不精準是可接受的權衡，見 SchemaUpgrader 的補欄位說明。
            e.Property(x => x.HasCorrelation).HasColumnName("has_correlation").HasDefaultValue(false);
            e.Property(x => x.WeeklyCheckupDate).HasColumnName("weekly_checkup_date");
            e.Property(x => x.ContentJson).HasColumnName("content_json");
            e.Property(x => x.OriginalRiskContentJson).HasColumnName("original_risk_content_json");
            e.Property(x => x.WriteRevision).HasColumnName("write_revision").HasDefaultValue(0L).IsConcurrencyToken();
            e.Property(x => x.RiskProjectionVersion).HasColumnName("risk_projection_version").HasDefaultValue(0);
            e.Property(x => x.RiskReviewStatus).HasColumnName("risk_review_status").HasMaxLength(24).HasDefaultValue("unchecked");
            e.HasIndex(x => new { x.RiskProjectionVersion, x.RecordId }).HasDatabaseName("IX_lf_daily_risk_projection");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.DetailPruned).HasColumnName("detail_pruned").HasDefaultValue(false);

            // 讀取面全面 SQL 化的抽出欄（回饋十九輪批次B）：只有這幾個欄位需要跨越單筆詳情頁
            // （仍讀 ContentJson）以外的清單／聚合路徑，其餘欄位（RiskBasis／TrendAssessment／
            // AI 敘事本文等）留在 blob——沒有查詢路徑需要在不解 blob 的情況下讀它們。
            // 舊列預設值不是正確資料，由 DailyRecordBackfiller 背景補齊（見 ExtractVersion）。
            e.Property(x => x.Headline).HasColumnName("headline").HasDefaultValue(string.Empty);
            e.Property(x => x.DataIncomplete).HasColumnName("data_incomplete").HasDefaultValue(false);
            e.Property(x => x.SecurityLogAvailable).HasColumnName("security_log_available");
            e.Property(x => x.ErrorCount).HasColumnName("error_count").HasDefaultValue(0);
            e.Property(x => x.WarningCount).HasColumnName("warning_count").HasDefaultValue(0);
            e.Property(x => x.AiAnalyzed).HasColumnName("ai_analyzed").HasDefaultValue(false);
            e.Property(x => x.AiPending).HasColumnName("ai_pending").HasDefaultValue(false);
            e.Property(x => x.AiDegradedAttempts).HasColumnName("ai_degraded_attempts").HasDefaultValue(0);
            // 日誌來源（AnalysisLogSource 數值）：NetIQ 涵蓋類統計要以 SQL 排除只有 PRTG 的主機日。
            e.Property(x => x.LogSource).HasColumnName("log_source").HasDefaultValue((short)0);
            // 存量回填的判定欄（取代 lf_top_issues 沿用的「record_date 是否為 MinValue」哨兵手法——
            // 這幾個欄位本身的合法值就含 0/false/空字串，沒有哪個值能安全地當「還沒回填」的訊號）。
            // 本輪寫入＝1；舊列預設 0，DailyRecordBackfiller 掃 &lt;1。has_correlation（P1-2 既有欄）
            // 的舊列回填一併掛在同一個版本號下，不另開一欄。
            e.Property(x => x.ExtractVersion).HasColumnName("extract_version").HasDefaultValue(0);

            // 錨定窗查詢（ReadRecent）與缺日判定（HasRecord）都以日期為主軸
            e.HasIndex(x => x.RecordDate);
            e.HasIndex(x => new { x.HostId, x.RecordDate });
            e.HasIndex(x => x.ExtractVersion).HasDatabaseName("IX_lf_daily_records_extract_version");   // DailyRecordBackfiller 的候選查詢
            e.HasIndex(x => new { x.AiPending, x.RecordDate }).HasDatabaseName("IX_lf_daily_records_ai_pending_record_date"); // 全域待補查詢（批次C）
            e.HasIndex(x => new { x.AiPending, x.DetailPruned }).HasDatabaseName("IX_lf_daily_records_ai_pending_pruned"); // CountPendingAi 覆蓋索引
            e.HasIndex(x => new { x.LogSource, x.RecordDate }).HasDatabaseName("IX_lf_daily_src_date"); // 排除只有 PRTG 的主機日
            // 可行動快照（ActionableOccurrences）的日層級篩選：risk_level IN (高/中) + 日期範圍。
            // 等值前導欄在前，範圍欄在後——只有 record_date 索引時整段期間都得逐列過濾 risk_level
            e.HasIndex(x => new { x.RiskLevel, x.RecordDate }).HasDatabaseName("IX_lf_daily_records_risk_date");
        });

        b.Entity<TopIssueRow>(e =>
        {
            e.ToTable("lf_top_issues");
            e.HasKey(x => x.IssueId);
            e.Property(x => x.IssueId).HasColumnName("issue_id").ValueGeneratedOnAdd();
            e.Property(x => x.RecordId).HasColumnName("record_id");
            e.Property(x => x.SourceName).HasColumnName("source_name").HasMaxLength(255);
            e.Property(x => x.SourceKey).HasColumnName("source_key").HasMaxLength(255);
            e.Property(x => x.EventId).HasColumnName("event_id");
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(20);
            e.Property(x => x.SeverityRank).HasColumnName("severity_rank");

            // 問題事實表的聚合維度（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P4／根因 C）：
            // 這張表原本只當「篩選子表」用（EXISTS 子查詢），拿不到主機與日期就無法在 SQL 端
            // 回答「這個問題影響幾台、跨哪段期間」——那正是需求「主視角改成問題」要的兩個數字。
            // 這四欄自父列與問題本身去正規化而來，寫入時一併填好，查詢端直接讀。
            e.Property(x => x.HostId).HasColumnName("host_id").HasDefaultValue(0L);
            e.Property(x => x.RecordDate).HasColumnName("record_date");
            e.Property(x => x.EventCount).HasColumnName("event_count").HasDefaultValue(0);
            e.Property(x => x.ElevatesDayRisk).HasColumnName("elevates_day_risk").HasDefaultValue(false);
            // 完整簽章的另外兩段：依問題視角以 (Source, EventId) 分組，但處理狀態是以
            // **完整簽章**（LogName|Source|EventId|EntryType）為鍵——少了這兩欄就 join 不到
            // 處理狀態，§10.6「排除已有結論的問題」也就做不出來（規劃 §8.1 缺陷 1）
            e.Property(x => x.LogName).HasColumnName("log_name").HasMaxLength(255).HasDefaultValue(string.Empty);
            e.Property(x => x.EntryType).HasColumnName("entry_type").HasDefaultValue(0);
            // 回饋十九輪批次B：依問題視角全面 SQL 化需要的最後兩欄。
            // KnownIssue：latest 快照用（依問題視角「已知問題」欄，只取最近一次出現的值）。
            // EventKey：Linux 完整簽章第五段，沒有它 IssueSignatureKey 組不回去，
            // 「同 program 不同規則」會在 SQL 端誤併成一組（規劃 §8.1 缺陷 1 的 Linux 版本）。
            e.Property(x => x.KnownIssue).HasColumnName("known_issue");
            e.Property(x => x.EventKey).HasColumnName("event_key").HasMaxLength(255).HasDefaultValue(string.Empty);
            e.Property(x => x.SourceObservationsJson).HasColumnName("source_observations_json");
            e.Property(x => x.SourceObservationsTruncated).HasColumnName("source_observations_truncated").HasDefaultValue(false);

            e.HasIndex(x => x.RecordId);
            e.HasIndex(x => new { x.EventId, x.SourceName });   // 跨主機同簽章查詢
            e.HasIndex(x => new { x.SourceKey, x.EventId, x.RecordDate }).HasDatabaseName("IX_lf_top_issues_source_key_event_date");
            e.HasIndex(x => x.Category);
            // 問題聚合的查詢形狀：期間 → 依簽章 GROUP BY
            e.HasIndex(x => new { x.RecordDate, x.SourceName, x.EventId }).HasDatabaseName("IX_lf_top_issues_date_signature");
            e.HasIndex(x => new { x.HostId, x.RecordDate }).HasDatabaseName("IX_lf_top_issues_host_date");
            // 問題彙總查詢（HostIdsByIssue/LatestOccurrences/DailyHostCounts）的形狀是
            // event_id IN (…) + record_date 範圍：(record_date, …) 的前導欄是範圍等於掃整段期間，
            // 這裡補「等值前導」版本讓最佳化器能先縮到指定問題再吃日期範圍
            e.HasIndex(x => new { x.EventId, x.RecordDate }).HasDatabaseName("IX_lf_top_issues_event_date");

            e.HasOne<DailyRecordRow>().WithMany().HasForeignKey(x => x.RecordId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── 處理狀態三表 ──────────────────────────────────────────────────────
        //
        // **主機以 host_name_key（大寫正規化）為比對鍵**，不是 host_name 原值，也不是 host_id：
        //   - 用原值不行：C# 全站以 OrdinalIgnoreCase 比對主機名，但 SQL 的 `=` 大小寫語意
        //     依 provider collation 而異（SQLite 預設 BINARY 區分大小寫、SqlServer 常見 CI）。
        //     同一份資料在兩個後端會有不同行為——EfAnalysisRecordStore.OwnedRows 已經為此
        //     踩過一次坑（用 UPPER() 正規化），不該在新表再踩一次。存正規化欄位比每次
        //     查詢都 UPPER() 更好：它走得到索引。
        //   - 刻意**不改用 host_id**（規劃 §8.1 缺陷 3 原本提議 host_id，實作時改回）：
        //     處理狀態的既有語意是「以**現行主機名稱**為鍵」，合併由呼叫端映射到存活主機處理
        //     （RecordListQueryService.HostNameOf）。改鍵會連帶改變改名時的行為，
        //     且遷移需要 name→id 解析與孤兒處理——那是另一個題目，不該夾在儲存層置換裡做。
        //     正規化欄位已經解掉 collation 這個真正的跨後端風險。
        //
        // **updated_at 是並發權杖**：換掉整份 blob 之後，原本靠 lf_blobs.UpdatedAt
        // （WEB-SPEC §10.4 的樂觀鎖）擋下的「兩個人同時標記同一個問題、後寫的靜默蓋掉先寫的」
        // 就沒有防線了。體檢 §0 把併發衝突列為未驗證項目，若不補這一層，它會從
        // 「未驗證」變成「確定會發生」。

        b.Entity<IssueHandlingRow>(e =>
        {
            e.ToTable("lf_issue_handling");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.HostNameKey).HasColumnName("host_name_key").HasMaxLength(255);
            e.Property(x => x.RecordDate).HasColumnName("record_date");
            e.Property(x => x.IssueKey).HasColumnName("issue_key").HasMaxLength(512);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(30);
            e.Property(x => x.ActorId).HasColumnName("actor_id");
            e.Property(x => x.ActorAccount).HasColumnName("actor_account").HasMaxLength(255);
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.DueDate).HasColumnName("due_date");
            e.Property(x => x.CaseId).HasColumnName("case_id").HasMaxLength(64);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsConcurrencyToken();
            // 首次寫入時間（回饋十九輪批次B，MTTA 保底）：只在 INSERT 時落，之後不隨狀態異動改變
            // ——UpdatedAt 已經是並發權杖、每次改狀態都會被覆寫，答不出「這一列何時第一次被人碰」。
            // 舊列為 null，本輪不回填（成效指標另案，見 BACKLOG），本輪也不建任何查詢消費它。
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            // 唯一鍵＝原 blob 的「同一 (主機, 日期, 問題) 只有一列」語意，由資料庫保證
            e.HasIndex(x => new { x.HostNameKey, x.RecordDate, x.IssueKey }).IsUnique().HasDatabaseName("IX_lf_issue_handling_unique");
            e.HasIndex(x => new { x.HostNameKey, x.RecordDate }).HasDatabaseName("IX_lf_issue_handling_host_date");   // GetForDay
            e.HasIndex(x => x.CaseId).HasDatabaseName("IX_lf_issue_handling_case_id");   // GetByCase
            e.HasIndex(x => new { x.IssueKey, x.UpdatedAt }).HasDatabaseName("IX_lf_issue_handling_issue_key_updated_at");   // GetLatestNote
        });

        b.Entity<IssueCaseRow>(e =>
        {
            e.ToTable("lf_issue_cases");
            e.HasKey(x => x.CaseId);
            e.Property(x => x.CaseId).HasColumnName("case_id").HasMaxLength(64);
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.HostNameKey).HasColumnName("host_name_key").HasMaxLength(255);
            e.Property(x => x.IssueKey).HasColumnName("issue_key").HasMaxLength(512);
            e.Property(x => x.IssueLabel).HasColumnName("issue_label").HasMaxLength(512);
            e.Property(x => x.PrtgEvidenceJson).HasColumnName("prtg_evidence_json");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(30);
            e.Property(x => x.HandlerId).HasColumnName("handler_id");
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.DueDate).HasColumnName("due_date");
            e.Property(x => x.FirstLinkedDate).HasColumnName("first_linked_date");
            e.Property(x => x.LastLinkedDate).HasColumnName("last_linked_date");
            e.Property(x => x.ClosedAt).HasColumnName("closed_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.CreatedByAccount).HasColumnName("created_by_account").HasMaxLength(255);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsConcurrencyToken();

            // GetOpen／GetOpenForHost：同一 (主機, 問題簽章) 至多一個進行中案件的查詢形狀
            e.HasIndex(x => new { x.HostNameKey, x.IssueKey, x.ClosedAt }).HasDatabaseName("IX_lf_issue_cases_host_issue_closed");
            e.HasIndex(x => new { x.HandlerId, x.ClosedAt }).HasDatabaseName("IX_lf_issue_cases_handler_closed");   // GetOpenByHandler／GetByHandler

            // 交辦單成員（work_order_id）與依問題查（source_key 正規化大寫，同 lf_issue_first_seen 慣例）。
            // source_key：由 issue_key 解析；null＝尚未解析（等背景整併補）、''＝解析失敗（無法依問題查）
            e.Property(x => x.WorkOrderId).HasColumnName("work_order_id");
            e.Property(x => x.SourceKey).HasColumnName("source_key").HasMaxLength(255);
            e.Property(x => x.SourceName).HasColumnName("source_name").HasMaxLength(255);
            e.Property(x => x.EventId).HasColumnName("event_id");
            e.Property(x => x.DaySyncPending).HasColumnName("day_sync_pending");
            e.Property(x => x.Cancelled).HasColumnName("cancelled");
            e.Property(x => x.BlocksRedispatch).HasColumnName("blocks_redispatch");
            e.Property(x => x.EscalatedAt).HasColumnName("escalated_at");
            e.Property(x => x.DaySyncIntent).HasColumnName("day_sync_intent");
            e.HasIndex(x => new { x.WorkOrderId, x.ClosedAt }).HasDatabaseName("IX_lf_issue_cases_work_order_closed");
            e.HasIndex(x => new { x.SourceKey, x.EventId, x.ClosedAt }).HasDatabaseName("IX_lf_issue_cases_issue_closed");
            e.HasIndex(x => x.DaySyncPending).HasDatabaseName("IX_lf_issue_cases_day_sync_pending");
        });

        b.Entity<WorkOrderRow>(e =>
        {
            e.ToTable("lf_work_orders");
            e.HasKey(x => x.WorkOrderId);
            e.Property(x => x.WorkOrderId).HasColumnName("work_order_id").ValueGeneratedOnAdd();
            e.Property(x => x.SourceName).HasColumnName("source_name").HasMaxLength(255);
            e.Property(x => x.SourceKey).HasColumnName("source_key").HasMaxLength(255);
            e.Property(x => x.EventId).HasColumnName("event_id");
            e.Property(x => x.IssueLabel).HasColumnName("issue_label").HasMaxLength(512);
            e.Property(x => x.HandlerId).HasColumnName("handler_id");
            e.Property(x => x.PreviousHandlerId).HasColumnName("previous_handler_id");
            e.Property(x => x.Origin).HasColumnName("origin").HasMaxLength(30);
            e.Property(x => x.ScopeKind).HasColumnName("scope_kind").HasMaxLength(30);
            e.Property(x => x.ScopeGroupIds).HasColumnName("scope_group_ids");
            e.Property(x => x.AutoAttach).HasColumnName("auto_attach");
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(1000);
            e.Property(x => x.DueDate).HasColumnName("due_date");
            e.Property(x => x.CreatedById).HasColumnName("created_by_id");
            e.Property(x => x.CreatedByAccount).HasColumnName("created_by_account").HasMaxLength(255);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.LastAppendedAt).HasColumnName("last_appended_at");
            e.Property(x => x.LastReplyAt).HasColumnName("last_reply_at");
            e.Property(x => x.AdminSeenAt).HasColumnName("admin_seen_at");
            e.Property(x => x.ContinuationStoppedReason).HasColumnName("continuation_stopped_reason").HasMaxLength(30);
            e.Property(x => x.ContinuationStoppedAt).HasColumnName("continuation_stopped_at");
            e.Property(x => x.ClosedAt).HasColumnName("closed_at");
            e.Property(x => x.ClosedReason).HasColumnName("closed_reason").HasMaxLength(30);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsConcurrencyToken();

            e.HasIndex(x => new { x.HandlerId, x.ClosedAt }).HasDatabaseName("IX_lf_work_orders_handler_closed");
            e.HasIndex(x => new { x.SourceKey, x.EventId, x.ClosedAt }).HasDatabaseName("IX_lf_work_orders_issue_closed");
            // 同一處理人同一問題至多一張進行中單，由資料庫保證。
            // 過濾條件必須含 source_key IS NOT NULL：SQL Server 唯一索引把 NULL 視為相等、SQLite 視為相異——
            // 不排除 NULL 的話，同一人兩張多問題單（source_key／event_id 皆 null）在 SQL Server 會撞索引、
            // 在 SQLite 不會，兩後端行為分岔。SchemaUpgrader 用同一字串補既有 DB（filtered／partial index 語法相同），
            // 兩處一致性由 SchemaUpgraderWorkOrderTests 守門。
            e.HasIndex(x => new { x.HandlerId, x.SourceKey, x.EventId })
                .IsUnique()
                .HasFilter("closed_at IS NULL AND source_key IS NOT NULL")
                .HasDatabaseName("IX_lf_work_orders_active_handler_issue");
        });

        b.Entity<WorkOrderEventRow>(e =>
        {
            e.ToTable("lf_work_order_events");
            e.HasKey(x => x.EventId);
            e.Property(x => x.EventId).HasColumnName("event_id").ValueGeneratedOnAdd();
            e.Property(x => x.WorkOrderId).HasColumnName("work_order_id");
            e.Property(x => x.Action).HasColumnName("action").HasMaxLength(30);
            e.Property(x => x.ActorId).HasColumnName("actor_id");
            e.Property(x => x.ActorAccount).HasColumnName("actor_account").HasMaxLength(255);
            e.Property(x => x.MemberDelta).HasColumnName("member_delta");
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(1000);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => new { x.WorkOrderId, x.CreatedAt }).HasDatabaseName("IX_lf_work_order_events_order_created");
        });

        b.Entity<RecordHandlingRow>(e =>
        {
            e.ToTable("lf_record_handling");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.HostNameKey).HasColumnName("host_name_key").HasMaxLength(255);
            e.Property(x => x.RecordDate).HasColumnName("record_date");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(30);
            e.Property(x => x.HandlerId).HasColumnName("handler_id");
            e.Property(x => x.DueDate).HasColumnName("due_date");
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsConcurrencyToken();

            e.HasIndex(x => new { x.HostNameKey, x.RecordDate }).IsUnique().HasDatabaseName("IX_lf_record_handling_unique");
            e.HasIndex(x => x.HandlerId).HasDatabaseName("IX_lf_record_handling_handler");   // GetByHandler
            e.HasIndex(x => x.Status).HasDatabaseName("IX_lf_record_handling_status");      // GetUnresolved
        });

        b.Entity<IssueFirstSeenRow>(e =>
        {
            e.ToTable("lf_issue_first_seen");
            e.HasKey(x => new { x.SourceKey, x.EventId });
            e.Property(x => x.SourceKey).HasColumnName("source_key").HasMaxLength(255);
            e.Property(x => x.EventId).HasColumnName("event_id");
            e.Property(x => x.SourceName).HasColumnName("source_name").HasMaxLength(255);
            e.Property(x => x.FirstSeen).HasColumnName("first_seen");
        });

        b.Entity<RiskyEventRow>(e =>
        {
            e.ToTable("lf_risky_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.HostId).HasColumnName("host_id");
            e.Property(x => x.Date).HasColumnName("date");
            e.Property(x => x.LogName).HasColumnName("log_name").HasMaxLength(255);
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(255);
            e.Property(x => x.SourceKey).HasColumnName("source_key").HasMaxLength(255);
            e.Property(x => x.EventId).HasColumnName("event_id");
            e.Property(x => x.EntryType).HasColumnName("entry_type");
            e.Property(x => x.EventTime).HasColumnName("event_time");
            e.Property(x => x.Message).HasColumnName("message");
            e.Property(x => x.SourceEvidenceJson).HasColumnName("source_evidence_json");
            e.Property(x => x.RuleId).HasColumnName("rule_id").HasMaxLength(LogForesight.Core.Analysis.RuleSchemaLimits.IdMaxLength);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => new { x.HostId, x.Date, x.SourceKey, x.EventId })
                .HasDatabaseName("IX_lf_risky_events_host_id_date_source_key_event_id");
            // AI 對話查詢形狀（host_id+date+source+event_id）；date 單獨一支供 Prune 清理
            e.HasIndex(x => new { x.HostId, x.Date, x.Source, x.EventId }).HasDatabaseName("IX_lf_risky_events_host_id_date_source_event_id");
            e.HasIndex(x => x.Date).HasDatabaseName("IX_lf_risky_events_date");
        });

        b.Entity<PermissionChangeRow>(e =>
        {
            e.ToTable("lf_permission_changes");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.ChangeId).HasColumnName("change_id").HasMaxLength(64);
            // 去重鍵刻意不設長度上限：它由「主機名(≤255)｜Ticks(19)｜EventId｜AlertText(≤503)」串成，
            // 最長可達約 790 字元。設成 nvarchar(512) 在 SQLite 上（TEXT 無長度）測不出來，
            // 到 SQL Server 會變成寫入時「字串或二進位資料會被截斷」。不要改回加長度。
            e.Property(x => x.DedupeKey).HasColumnName("dedupe_key");
            // 去重鍵的 SHA-256 十六進位（固定 64 字元，可建索引）；舊列為 NULL，由背景回填補齊
            e.Property(x => x.DedupeKeyHash).HasColumnName("dedupe_key_hash").HasMaxLength(64);
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.HostNameKey).HasColumnName("host_name_key").HasMaxLength(255);
            e.Property(x => x.DetectedAt).HasColumnName("detected_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            // Target 直接來自事件訊息的 Object Name／Group Name，Windows 長路徑（\?\ 前綴、
            // 深層 UNC 分享）輕易超過 512 字元。設長度上限在 SQLite（TEXT 無長度）測不出來，
            // 到 SQL Server 會變成寫入時截斷例外，讓整批夜間分析的權限異動寫入失敗。
            // 它沒有索引，不設上限沒有代價。
            e.Property(x => x.Target).HasColumnName("target");
            e.Property(x => x.ChangeType).HasColumnName("change_type").HasMaxLength(64);
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(64);
            e.Property(x => x.IsPrivilegedTarget).HasColumnName("is_privileged_target");
            e.Property(x => x.InitiatorAccount).HasColumnName("initiator_account").HasMaxLength(255);
            e.Property(x => x.TargetAccount).HasColumnName("target_account").HasMaxLength(255);
            e.Property(x => x.ObjectType).HasColumnName("object_type").HasMaxLength(64);
            // 處理程序名稱是完整路徑，不設長度上限（同 target 欄的理由）
            e.Property(x => x.ProcessName).HasColumnName("process_name");
            e.Property(x => x.CoveredFrom).HasColumnName("covered_from");
            e.Property(x => x.CoveredTo).HasColumnName("covered_to");
            e.Property(x => x.PairCount).HasColumnName("pair_count");
            e.Property(x => x.BeforeValue).HasColumnName("before_value");
            e.Property(x => x.AfterValue).HasColumnName("after_value");
            e.Property(x => x.AlertText).HasColumnName("alert_text");
            // 原始事件訊息不設長度上限（同 target／process_name 的理由）：Windows 事件訊息長度不可預期，
            // 設上限在 SQLite（TEXT 無長度）測不出來，到 SQL Server 會變成寫入時的截斷例外
            e.Property(x => x.RawText).HasColumnName("raw_text");
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(64);
            e.Property(x => x.EventId).HasColumnName("event_id");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(30);
            e.Property(x => x.ConfirmedBy).HasColumnName("confirmed_by");
            e.Property(x => x.ConfirmedByAccount).HasColumnName("confirmed_by_account").HasMaxLength(255);
            e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at");
            e.Property(x => x.ConfirmNote).HasColumnName("confirm_note");

            // dedupe_key 本身太長不適合當索引鍵（nvarchar(max)）；以條件查詢它的四個方法改走固定長度的
            // dedupe_key_hash 一般索引（不加唯一約束，雜湊相同仍會再比對原鍵）。
            // GetDedupeKeysForHost 走 (host_name_key, detected_at) 複合索引後才投影 dedupe_key。
            e.HasIndex(x => x.DedupeKeyHash).HasDatabaseName("IX_lf_permission_changes_dedupe_key_hash");
            e.HasIndex(x => x.ChangeId).IsUnique().HasDatabaseName("IX_lf_permission_changes_change_id");
            e.HasIndex(x => new { x.Status, x.DetectedAt }).HasDatabaseName("IX_lf_permission_changes_status_detected_at");
            e.HasIndex(x => x.DetectedAt).HasDatabaseName("IX_lf_permission_changes_detected_at");
            e.HasIndex(x => new { x.HostNameKey, x.DetectedAt }).HasDatabaseName("IX_lf_permission_changes_host_detected");
            e.HasIndex(x => new { x.Category, x.Status }).HasDatabaseName("IX_lf_permission_changes_category_status");
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_lf_permission_changes_created_at");
        });

        b.Entity<ReportRow>(e =>
        {
            e.ToTable("lf_reports");
            e.HasKey(x => x.ReportId);
            e.Property(x => x.ReportId).HasColumnName("report_id").ValueGeneratedOnAdd();
            // host_id 刻意不設 FK：主機登記失敗時它是 0（全站的 HostIdentity 慣例是
            // 「host_id = 0 時改以 host_name 歸戶」），設 FK 會讓當晚的報告寫入直接拋，
            // 把「報告寫不出來」升級成「整趟分析失敗」。host_name 是那條 fallback 的歸戶鍵。
            e.Property(x => x.HostId).HasColumnName("host_id");
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.ReportDate).HasColumnName("report_date");
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(20);
            e.Property(x => x.RiskLevel).HasColumnName("risk_level").HasMaxLength(10);
            e.Property(x => x.Categories).HasColumnName("categories").HasMaxLength(200);
            e.Property(x => x.FileName).HasColumnName("file_name").HasMaxLength(255);
            e.Property(x => x.Content).HasColumnName("content");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            // 唯一鍵＝upsert 的判定鍵：重新分析同一天要就地取代，不是留兩份讓使用者猜哪份是現行的。
            // **host_name 必須納入鍵**：host_id = 0 是「未登記」的哨兵值而不是一台主機，
            // 兩台都還沒登記成功的主機在同一天會撞同一個鍵，只留 host_id 就會讓其中一台的
            // 報告覆蓋另一台——那正是本輪要修掉的檔名碰撞 bug 換個地方重演。
            e.HasIndex(x => new { x.HostId, x.HostName, x.ReportDate, x.Kind }).IsUnique().HasDatabaseName("IX_lf_reports_host_date_kind");
            // 保留期清理依 created_at（不是 report_date）：重跑 100 天前的主機日時，
            // 依 report_date 清理會讓剛補出來的報告立刻消失。理由同 lf_permission_changes。
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_lf_reports_created_at");
        });

        // ── PRTG 鏡像層資料表 ──────────────────────────────────────────
        //
        // 鏡像 PRTG 設備、感測器、狀態變更、每小時聚合值與主機映射。
        // 比照既有資料表：單參數 ToTable（零 schema 前綴）、欄名全小寫 snake_case、
        // 時間欄位一律 DateTime（本地時間）。
        b.Entity<PrtgDeviceRow>(e =>
        {
            e.ToTable("lf_prtg_devices");
            e.HasKey(x => x.Objid);
            e.Property(x => x.Objid).HasColumnName("objid").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(255);
            e.Property(x => x.GroupPath).HasColumnName("group_path").HasMaxLength(512);
            e.Property(x => x.Ip).HasColumnName("ip").HasMaxLength(64);
            e.Property(x => x.Tags).HasColumnName("tags");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(64);
            e.Property(x => x.DependencyObjid).HasColumnName("dependency_objid");
            e.Property(x => x.Paused).HasColumnName("paused");
            e.Property(x => x.SyncedAt).HasColumnName("synced_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => x.Ip).HasDatabaseName("IX_lf_prtg_devices_ip");
        });

        b.Entity<PrtgSensorRow>(e =>
        {
            e.ToTable("lf_prtg_sensors");
            e.HasKey(x => x.Objid);
            e.Property(x => x.Objid).HasColumnName("objid").ValueGeneratedNever();
            e.Property(x => x.DeviceObjid).HasColumnName("device_objid");
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(255);
            e.Property(x => x.SensorType).HasColumnName("sensor_type").HasMaxLength(128);
            e.Property(x => x.Tags).HasColumnName("tags");
            e.Property(x => x.Unit).HasColumnName("unit").HasMaxLength(64);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(64);
            e.Property(x => x.ThresholdsJson).HasColumnName("thresholds_json");
            e.Property(x => x.DependencyObjid).HasColumnName("dependency_objid");
            e.Property(x => x.Paused).HasColumnName("paused");
            // Category / CategorySource 是 sensor 語意分類欄位：每日結構同步後依補充對照＋內建對照重算 null 或來源為 auto 的列（category_source=auto），來源非 auto 的人工值不覆蓋（docs/PRTG-SPEC.md §2）。
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(64);
            e.Property(x => x.CategorySource).HasColumnName("category_source").HasMaxLength(16);
            e.Property(x => x.SyncedAt).HasColumnName("synced_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => x.DeviceObjid).HasDatabaseName("IX_lf_prtg_sensors_device");
            e.HasIndex(x => x.SensorType).HasDatabaseName("IX_lf_prtg_sensors_type");
        });

        b.Entity<PrtgStateChangeRow>(e =>
        {
            e.ToTable("lf_prtg_state_changes");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.SensorObjid).HasColumnName("sensor_objid");
            e.Property(x => x.ChangedAt).HasColumnName("changed_at");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(64);
            e.Property(x => x.PrevStatus).HasColumnName("prev_status").HasMaxLength(64);
            e.Property(x => x.Message).HasColumnName("message");
            e.Property(x => x.Quality).HasColumnName("quality").HasMaxLength(16);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => new { x.SensorObjid, x.ChangedAt }).HasDatabaseName("IX_lf_prtg_state_ch_sensor");
            e.HasIndex(x => new { x.SensorObjid, x.Id }).HasDatabaseName("IX_lf_prtg_sc_purge_sensor");
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_lf_prtg_state_ch_created");
        });

        b.Entity<PrtgValueRow>(e =>
        {
            e.ToTable("lf_prtg_values");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.SensorObjid).HasColumnName("sensor_objid");
            e.Property(x => x.PeriodStart).HasColumnName("period_start");
            e.Property(x => x.AvgValue).HasColumnName("avg_value");
            e.Property(x => x.MinValue).HasColumnName("min_value");
            e.Property(x => x.MaxValue).HasColumnName("max_value");
            e.Property(x => x.Coverage).HasColumnName("coverage");
            e.Property(x => x.Quality).HasColumnName("quality").HasMaxLength(16);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => new { x.SensorObjid, x.PeriodStart }).IsUnique().HasDatabaseName("IX_lf_prtg_values_uniq");
            e.HasIndex(x => new { x.SensorObjid, x.Id }).HasDatabaseName("IX_lf_prtg_val_purge_sensor");
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_lf_prtg_values_created");
        });

        b.Entity<PrtgScopePurgeJobRow>(e =>
        {
            e.ToTable("lf_prtg_scope_purge_jobs");
            e.HasKey(x => x.JobId);
            e.Property(x => x.JobId).HasColumnName("job_id").HasMaxLength(36);
            e.Property(x => x.ActorId).HasColumnName("actor_id");
            e.Property(x => x.ParentJobId).HasColumnName("parent_job_id").HasMaxLength(100);
            e.Property(x => x.PreviousJobId).HasColumnName("previous_job_id").HasMaxLength(36);
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(24);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(24);
            e.Property(x => x.ActiveOwner).HasColumnName("active_owner").HasMaxLength(24);
            e.Property(x => x.LeaseExpiresAtUtc).HasColumnName("lease_expires_at_utc");
            e.Property(x => x.KeepSetJson).HasColumnName("keep_set_json");
            e.Property(x => x.CandidateSensorIdsJson).HasColumnName("candidate_sensor_ids_json");
            e.Property(x => x.ScopeFenceJson).HasColumnName("scope_fence_json");
            e.Property(x => x.ScopeFingerprint).HasColumnName("scope_fingerprint").HasMaxLength(128);
            e.Property(x => x.AcceptedAtUtc).HasColumnName("accepted_at_utc");
            e.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");
            e.Property(x => x.ValuesWatermark).HasColumnName("values_watermark");
            e.Property(x => x.StateChangesWatermark).HasColumnName("state_changes_watermark");
            e.Property(x => x.ValuesCursor).HasColumnName("values_cursor");
            e.Property(x => x.StateChangesCursor).HasColumnName("state_changes_cursor");
            e.Property(x => x.CandidateValues).HasColumnName("candidate_values");
            e.Property(x => x.CandidateStateChanges).HasColumnName("candidate_state_changes");
            e.Property(x => x.DeletedValues).HasColumnName("deleted_values");
            e.Property(x => x.DeletedStateChanges).HasColumnName("deleted_state_changes");
            e.Property(x => x.RemainingValues).HasColumnName("remaining_values");
            e.Property(x => x.RemainingStateChanges).HasColumnName("remaining_state_changes");
            e.Property(x => x.OtherwiseRemovedValues).HasColumnName("otherwise_removed_values");
            e.Property(x => x.OtherwiseRemovedStateChanges).HasColumnName("otherwise_removed_state_changes");
            e.Property(x => x.CountsReconciled).HasColumnName("counts_reconciled");
            e.Property(x => x.MonitoredDevices).HasColumnName("monitored_devices");
            e.Property(x => x.PermissionRevision).HasColumnName("permission_revision");
            e.Property(x => x.AuthFingerprint).HasColumnName("auth_fingerprint").HasMaxLength(128);
            e.Property(x => x.StopReason).HasColumnName("stop_reason");
            e.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            e.HasIndex(x => new { x.Status, x.UpdatedAtUtc }).HasDatabaseName("IX_lf_prtg_scope_purge_status");
            e.HasIndex(x => x.ActiveOwner).IsUnique().HasFilter("active_owner IS NOT NULL")
                .HasDatabaseName("UX_lf_prtg_scope_purge_active_owner");
        });

        b.Entity<PrtgSampledBatchRow>(e =>
        {
            e.ToTable("lf_prtg_sampled_batches");
            e.HasKey(x => x.BatchId);
            e.Property(x => x.BatchId).HasColumnName("batch_id").HasMaxLength(36);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_lf_prtg_batch_created");
        });

        b.Entity<PrtgValueFillAttemptRow>(e =>
        {
            e.ToTable("lf_prtg_value_fill_attempts");
            e.HasKey(x => new { x.SensorObjid, x.Day });
            e.Property(x => x.SensorObjid).HasColumnName("sensor_objid");
            e.Property(x => x.Day).HasColumnName("day");
            e.Property(x => x.AskedAt).HasColumnName("asked_at");
            e.Property(x => x.Result).HasColumnName("result").HasMaxLength(16);
            e.Property(x => x.DaySettled).HasColumnName("day_settled");
            e.Property(x => x.UsableBefore).HasColumnName("usable_before");
            e.Property(x => x.UsableAfter).HasColumnName("usable_after");
        });

        b.Entity<PrtgHostMapRow>(e =>
        {
            e.ToTable("lf_prtg_host_map");
            e.HasKey(x => new { x.MapDate, x.DeviceObjid });
            e.Property(x => x.MapDate).HasColumnName("map_date");
            e.Property(x => x.DeviceObjid).HasColumnName("device_objid");
            e.Property(x => x.Ip).HasColumnName("ip").HasMaxLength(64);
            e.Property(x => x.HostId).HasColumnName("host_id");
            e.Property(x => x.HostName).HasColumnName("host_name").HasMaxLength(255);
            e.Property(x => x.MapStatus).HasColumnName("map_status").HasMaxLength(16);
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(512);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_lf_prtg_host_map_created");
        });

        b.Entity<PrtgManualMapRow>(e =>
        {
            e.ToTable("lf_prtg_manual_map");
            e.HasKey(x => x.DeviceObjid);
            // PRTG owns this key; EnsureCreated must not generate an IDENTITY.
            e.Property(x => x.DeviceObjid).HasColumnName("device_objid").ValueGeneratedNever();
            e.Property(x => x.HostId).HasColumnName("host_id");
            e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(64);
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(512);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => x.HostId).HasDatabaseName("IX_lf_prtg_manual_map_host");
        });

        b.Entity<PrtgIpExcludeRow>(e =>
        {
            e.ToTable("lf_prtg_ip_excludes");
            e.HasKey(x => x.Ip);
            e.Property(x => x.Ip).HasColumnName("ip").HasMaxLength(64);
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(512);
            e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(64);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<PrtgTransferSessionRow>(e =>
        {
            e.ToTable("lf_prtg_transfer_sessions", t =>
            {
                t.HasCheckConstraint("CK_lf_prtg_transfer_sessions_size",
                    "declared_bytes > 0 AND chunk_count > 0 AND received_bytes >= 0 AND received_bytes <= declared_bytes AND received_chunks >= 0 AND received_chunks <= chunk_count");
                t.HasCheckConstraint("CK_lf_prtg_transfer_sessions_buffer",
                    "active_write_bytes >= 0 AND active_write_bytes <= 16777216");
                t.HasCheckConstraint("CK_lf_prtg_transfer_sessions_state",
                    "state IN ('receiving','validating','validation-failed','complete','abandoned')");
                t.HasCheckConstraint("CK_lf_prtg_transfer_sessions_manifest",
                    isSqlite
                        ? "result_manifest_json IS NULL OR length(CAST(result_manifest_json AS BLOB)) <= 65536"
                        : "result_manifest_json IS NULL OR DATALENGTH([result_manifest_json]) <= 131072");
            });
            e.HasKey(x => x.TransferId);
            e.Property(x => x.TransferId).HasColumnName("transfer_id");
            e.Property(x => x.OwnerId).HasColumnName("owner_id").HasMaxLength(128).IsRequired();
            e.Property(x => x.ScopeHash).HasColumnName("scope_hash").HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(x => x.SourceIdentityHash).HasColumnName("source_identity_hash").HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(x => x.DeclaredBytes).HasColumnName("declared_bytes");
            e.Property(x => x.ChunkCount).HasColumnName("chunk_count");
            e.Property(x => x.PackageSha256).HasColumnName("package_sha256").HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(x => x.ReceivedBytes).HasColumnName("received_bytes");
            e.Property(x => x.ReceivedChunks).HasColumnName("received_chunks");
            e.Property(x => x.State).HasColumnName("state").HasMaxLength(24).IsRequired();
            e.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
            e.Property(x => x.ActiveWriteId).HasColumnName("active_write_id");
            e.Property(x => x.ActiveWriteBytes).HasColumnName("active_write_bytes");
            e.Property(x => x.ActiveWriteUntilUtc).HasColumnName("active_write_until_utc").HasConversion(UtcTicksConverter);
            e.Property(x => x.LeaseOwner).HasColumnName("lease_owner").HasMaxLength(128);
            e.Property(x => x.LeaseUntilUtc).HasColumnName("lease_until_utc").HasConversion(UtcTicksConverter);
            e.Property(x => x.ResultManifestJson).HasColumnName("result_manifest_json");
            e.Property(x => x.FailureCode).HasColumnName("failure_code").HasMaxLength(64);
            e.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc").HasConversion(UtcTicksConverter);
            e.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc").HasConversion(UtcTicksConverter);
            e.Property(x => x.CompletedAtUtc).HasColumnName("completed_at_utc").HasConversion(UtcTicksConverter);
            e.Property(x => x.AbandonedAtUtc).HasColumnName("abandoned_at_utc").HasConversion(UtcTicksConverter);
            e.Property(x => x.CleanupAfterOrdinal).HasColumnName("cleanup_after_ordinal").HasDefaultValue(-1);
            e.HasIndex(x => new { x.State, x.TransferId }).HasDatabaseName("IX_lf_prtg_transfer_state_id");
            e.HasIndex(x => new { x.State, x.ActiveWriteUntilUtc }).HasDatabaseName("IX_lf_prtg_transfer_write");
            e.HasIndex(x => new { x.State, x.UpdatedAtUtc, x.TransferId }).HasDatabaseName("IX_lf_prtg_transfer_cleanup");
        });

        b.Entity<PrtgTransferChunkRow>(e =>
        {
            e.ToTable("lf_prtg_transfer_chunks", t =>
                t.HasCheckConstraint("CK_lf_prtg_transfer_chunks_payload",
                    isSqlite
                        ? "ordinal >= 0 AND byte_length > 0 AND byte_length <= 4194304 AND length(payload) = byte_length"
                        : "ordinal >= 0 AND byte_length > 0 AND byte_length <= 4194304 AND DATALENGTH([payload]) = byte_length"));
            e.HasKey(x => new { x.TransferId, x.Ordinal });
            e.Property(x => x.TransferId).HasColumnName("transfer_id");
            e.Property(x => x.Ordinal).HasColumnName("ordinal");
            e.Property(x => x.Payload).HasColumnName("payload").IsRequired();
            e.Property(x => x.ByteLength).HasColumnName("byte_length");
            e.Property(x => x.Sha256).HasColumnName("sha256").HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(x => x.AcceptedAtUtc).HasColumnName("accepted_at_utc").HasConversion(UtcTicksConverter);
            e.HasOne(x => x.Session).WithMany().HasForeignKey(x => x.TransferId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

/// <summary>每日分析紀錄列（抽出過濾/排序欄＋整筆 JSON）。↔ lf_daily_records</summary>
public class DailyRecordRow
{
    public long RecordId { get; set; }
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public DateTime RecordDate { get; set; }
    public string RiskLevel { get; set; } = string.Empty;
    public bool HasCorrelation { get; set; }
    public DateTime? WeeklyCheckupDate { get; set; }
    public string ContentJson { get; set; } = string.Empty;
    public string? OriginalRiskContentJson { get; set; }
    public long WriteRevision { get; set; }
    public int RiskProjectionVersion { get; set; }
    public string RiskReviewStatus { get; set; } = "unchecked";
    public DateTime CreatedAt { get; set; }

    /// <summary>標記詳情是否已因超過保留期而被清除，以確保夜間作業冪等性</summary>
    public bool DetailPruned { get; set; }

    // ── 讀取面 SQL 化的抽出欄（回饋十九輪批次B）──────────────────────────

    public string Headline { get; set; } = string.Empty;
    public bool DataIncomplete { get; set; }
    public bool? SecurityLogAvailable { get; set; }
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public bool AiAnalyzed { get; set; }
    public bool AiPending { get; set; }

    /// <summary>AI 回覆連續格式異常（降級）的次數；重標待補時歸零，達上限即放棄。↔ <see cref="LogForesight.Core.Models.DailyAnalysisRecord.AiDegradedAttempts"/></summary>
    public int AiDegradedAttempts { get; set; }
    /// <summary><see cref="LogForesight.Core.Models.AnalysisLogSource"/> 的數值；舊列由 DailyRecordBackfiller 依 ContentJson 回填。</summary>
    public short LogSource { get; set; }

    /// <summary>存量回填的版本號：本輪寫入＝1，舊列預設 0。不是布林是因為未來若再擴充抽出欄，
    /// 版本號可以往上加而不必再想一個新的哨兵值。</summary>
    public int ExtractVersion { get; set; }
}

/// <summary>
/// 問題簽章列。原本只是「供過濾的抽出欄」，自 P4 起同時是**問題聚合的事實表**
/// （docs/archive/SCALE-ISSUE-FIRST-PLAN.md 根因 C）——讀取單筆紀錄的權威來源仍是
/// <see cref="DailyRecordRow.ContentJson"/>，但「這個問題影響幾台、跨哪段期間、
/// 出現幾天」改由這張表 GROUP BY 直接回答，不再把整段期間的紀錄撈回記憶體。
/// ↔ lf_top_issues
/// </summary>
public class TopIssueRow
{
    public long IssueId { get; set; }
    public long RecordId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    /// <summary>依 WorkOrderIssueKey.SourceKeyOf 寫入；null 表示升級後尚待背景回填。</summary>
    public string? SourceKey { get; set; }
    public int EventId { get; set; }
    public string Category { get; set; } = string.Empty;
    public int SeverityRank { get; set; }

    // ── 聚合維度（P4 新增，自父列與問題本身去正規化）──────────────────────

    /// <summary>**存活主機** id（合併過的主機以 HostLookup 映射後寫入）——
    /// 直接用紀錄自帶的 host_id 會讓同一台實體機器的墓碑列與存活列各算一台（規劃 §8.1 缺陷 2）</summary>
    public long HostId { get; set; }

    public DateTime RecordDate { get; set; }

    /// <summary>當日該問題的事件次數（<see cref="LogIssueSignature.Count"/>）</summary>
    public int EventCount { get; set; }

    /// <summary>命中「重大」旗標（規劃 §10.2 維度 1 的既有缺口：這個旗標過去只在詳情頁看得到）</summary>
    public bool ElevatesDayRisk { get; set; }

    /// <summary>完整簽章的第一段——與 <see cref="EntryType"/> 一起才能組回 IssueSignatureKey 去 join 處理狀態</summary>
    public string LogName { get; set; } = string.Empty;

    /// <summary>完整簽章的第四段（<see cref="LogForesight.Core.Models.LogEntryType"/> 的整數值）</summary>
    public int EntryType { get; set; }

    /// <summary>命中規則表時的已知問題說明（latest 快照，同一 RecordId 內只有一個值）——
    /// 依問題視角全面 SQL 化用（回饋十九輪批次B），未命中為 null</summary>
    public string? KnownIssue { get; set; }

    /// <summary>Linux 完整簽章第五段（回饋十九輪批次B，補上 v1 刻意省略的欄位）：
    /// 沒有它，SQL 端無法組回完整 <c>IssueSignatureKey</c> 去 join 處理狀態，
    /// 「同一個 program 命中不同規則」會被併成同一組。Windows 事件恆為空字串。</summary>
    public string EventKey { get; set; } = string.Empty;
    /// <summary>Bounded SourceEvidence JSON; null on pre-provenance rows.</summary>
    public string? SourceObservationsJson { get; set; }
    public bool SourceObservationsTruncated { get; set; }
}

/// <summary>風險 log 暫存一列（docs/archive/WEB-SCHEDULER-PLAN.md §2）。↔ lf_risky_events</summary>
public class RiskyEventRow
{
    public long Id { get; set; }
    public long HostId { get; set; }
    public DateTime Date { get; set; }
    public string LogName { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    /// <summary>依 WorkOrderIssueKey.SourceKeyOf 寫入；舊列在背景回填完成前為 null。</summary>
    public string? SourceKey { get; set; }
    public int EventId { get; set; }
    public LogEntryType EntryType { get; set; }
    public DateTime EventTime { get; set; }
    public string Message { get; set; } = string.Empty;
    /// <summary>Bounded SourceEvidence JSON captured before message truncation.</summary>
    public string? SourceEvidenceJson { get; set; }
    public string? RuleId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 主機名稱的正規化鍵：全站以 <see cref="StringComparer.OrdinalIgnoreCase"/> 比對主機名，
/// 但 SQL 的大小寫語意依 provider collation 而異。存正規化欄位讓兩個後端行為一致，
/// 且比每次查詢都 <c>UPPER()</c> 更好——它走得到索引。
/// 主機名為 ASCII，<c>ToUpperInvariant</c> 等價 OrdinalIgnoreCase。
/// </summary>
public static class HostNameKey
{
    public static string Of(string hostName) => (hostName ?? string.Empty).ToUpperInvariant();
}

/// <summary>問題層級處理狀態的一列。↔ lf_issue_handling</summary>
public class IssueHandlingRow
{
    public long Id { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string HostNameKey { get; set; } = string.Empty;
    public DateTime RecordDate { get; set; }
    public string IssueKey { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public long? ActorId { get; set; }
    public string ActorAccount { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTime? DueDate { get; set; }
    public string? CaseId { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>首次寫入時間（回饋十九輪批次B）。舊列為 null，本輪不消費、不回填。</summary>
    public DateTime? CreatedAt { get; set; }
}

/// <summary>
/// 問題的機房首見日（回饋十九輪批次G 呈現，批次B 落地）。↔ lf_issue_first_seen
///
/// **與 <see cref="TopIssueRow.RecordDate"/> 的 MIN 不同**：問題聚合查詢的 FirstSeen
/// 受查詢期間截斷（選近 7 天時半年前就存在的老問題會顯示成「7 天前首見」），這張表
/// 寫入時 insert-if-absent，之後不論查詢哪個期間、不論（未來的）保留期怎麼修剪歷史紀錄，
/// 這個日期都不會變——它答的是「這個問題第一次在機房出現是什麼時候」，不是「這次查詢
/// 看到的最早一筆」。鍵刻意用 <see cref="SourceKey"/>（正規化大寫，同 HostNameKey 的
/// collation-safety 理由）＋EventId，不含 LogName/EntryType：首見的語意是「這個問題」
/// （依問題視角的分組鍵），不是某個完整簽章第一次出現。
/// </summary>
public class IssueFirstSeenRow
{
    public string SourceKey { get; set; } = string.Empty;
    public int EventId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
}

/// <summary>問題案件的一列。↔ lf_issue_cases</summary>
public class IssueCaseRow
{
    public string? PrtgEvidenceJson { get; set; }
    public string CaseId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string HostNameKey { get; set; } = string.Empty;
    public string IssueKey { get; set; } = string.Empty;
    public string IssueLabel { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public long? HandlerId { get; set; }
    public string? Note { get; set; }
    public DateTime? DueDate { get; set; }
    public DateTime FirstLinkedDate { get; set; }
    public DateTime LastLinkedDate { get; set; }
    public DateTime? ClosedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedByAccount { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
    public long? WorkOrderId { get; set; }

    /// <summary>SourceName 的正規化大寫；null＝尚未解析、''＝解析失敗（視同無法依問題查）</summary>
    public string? SourceKey { get; set; }
    public string? SourceName { get; set; }
    public int? EventId { get; set; }
    public bool DaySyncPending { get; set; }
    public bool Cancelled { get; set; }

    /// <summary>這次結案是否擋住之後的派工；null＝未指定（視為擋）</summary>
    public bool? BlocksRedispatch { get; set; }
    public DateTime? EscalatedAt { get; set; }

    /// <summary>待背景同步的逐日寫入意圖（CaseDayIntent 的 JSON）；null＝無待同步</summary>
    public string? DaySyncIntent { get; set; }
}

/// <summary>交辦單的一列。↔ lf_work_orders</summary>
public class WorkOrderRow
{
    public long WorkOrderId { get; set; }
    public string? SourceName { get; set; }

    /// <summary>SourceName 的正規化大寫，比對與索引一律用它</summary>
    public string? SourceKey { get; set; }
    public int? EventId { get; set; }
    public string IssueLabel { get; set; } = string.Empty;
    public long HandlerId { get; set; }

    /// <summary>最近一次被改派走的處理人（唯讀存取）；null＝從未被改派</summary>
    public long? PreviousHandlerId { get; set; }
    public string Origin { get; set; } = string.Empty;
    public string ScopeKind { get; set; } = string.Empty;

    /// <summary>逗號分隔的主機群組 id；空清單＝空字串（轉換在 store）</summary>
    public string ScopeGroupIds { get; set; } = string.Empty;
    public bool AutoAttach { get; set; }
    public string? Note { get; set; }
    public DateTime? DueDate { get; set; }
    public long? CreatedById { get; set; }
    public string CreatedByAccount { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastAppendedAt { get; set; }
    public DateTime? LastReplyAt { get; set; }

    /// <summary>具 Assign 的使用者最近開啟詳情的時間（未讀回覆判定）；null＝從未開啟</summary>
    public DateTime? AdminSeenAt { get; set; }

    /// <summary>續掛已停止的原因代碼（<see cref="ContinuationStopReasons"/>）；null＝沒有被擋</summary>
    public string? ContinuationStoppedReason { get; set; }

    public DateTime? ContinuationStoppedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedReason { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>交辦單異動事件的一列。↔ lf_work_order_events</summary>
public class WorkOrderEventRow
{
    public long EventId { get; set; }
    public long WorkOrderId { get; set; }
    public string Action { get; set; } = string.Empty;
    public long? ActorId { get; set; }
    public string ActorAccount { get; set; } = string.Empty;
    public int MemberDelta { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>日層級處理狀態快照的一列。↔ lf_record_handling</summary>
public class RecordHandlingRow
{
    public long Id { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string HostNameKey { get; set; } = string.Empty;
    public DateTime RecordDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public long? HandlerId { get; set; }
    public DateTime? DueDate { get; set; }
    public string? Note { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>webdata 整份 JSON 內容的一列（key＝store 名稱，如 "users"）。↔ lf_blobs</summary>
public class BlobRow
{
    public string BlobKey { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }

    /// <summary>供上層快取判定用的單調遞增版本號，與 UpdatedAt（並發權杖）用途不同。</summary>
    public long Version { get; set; }
}

/// <summary>append-only JSONL 的一行（log_key＝來源，如 "audit"；seq 自增即附加順序）。↔ lf_log_lines</summary>
public class LogLineRow
{
    public long Seq { get; set; }
    public string LogKey { get; set; } = string.Empty;
    public string Line { get; set; } = string.Empty;

    /// <summary>插入時間；schema 升級前寫入的既存列為 null（見 <see cref="SchemaUpgrader"/>）</summary>
    public DateTime? CreatedAt { get; set; }
}

/// <summary>權限異動檢核一列（含人工確認狀態）。↔ lf_permission_changes</summary>
public class PermissionChangeRow
{
    public long Id { get; set; }
    public string ChangeId { get; set; } = string.Empty;
    public string DedupeKey { get; set; } = string.Empty;

    /// <summary><see cref="DedupeKey"/> 的 SHA-256 十六進位（小寫 64 字元）。寫入時由 <c>LfDbContext.PrepareForSave</c> 統一計算；
    /// 升級前的既有列為 null，回填完成（<c>PermissionChangeDedupeBackfiller.Ready</c>）前查詢不依賴它。</summary>
    public string? DedupeKeyHash { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string HostNameKey { get; set; } = string.Empty;
    public DateTime DetectedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string Target { get; set; } = string.Empty;
    public string ChangeType { get; set; } = string.Empty;
    public string Category { get; set; } = "other";
    public bool IsPrivilegedTarget { get; set; }
    public string? InitiatorAccount { get; set; }
    public string? TargetAccount { get; set; }

    /// <summary>4670 的物件類型／處理程序名稱（見 PermissionChangeRecord）</summary>
    public string? ObjectType { get; set; }

    public string? ProcessName { get; set; }

    /// <summary>彙總列涵蓋的事件時間區間與對數（逐則列為 null，見 PermissionChangeRecord）</summary>
    public DateTime? CoveredFrom { get; set; }

    public DateTime? CoveredTo { get; set; }

    public int? PairCount { get; set; }

    public string BeforeValue { get; set; } = string.Empty;
    public string AfterValue { get; set; } = string.Empty;
    public string AlertText { get; set; } = string.Empty;

    /// <summary>未截斷的原始事件訊息（回饋二十八輪 P9）。升級前寫入的列與彙總列為 null</summary>
    public string? RawText { get; set; }

    public string Source { get; set; } = "本機監控";
    public int? EventId { get; set; }
    public string Status { get; set; } = "pending";
    public long? ConfirmedBy { get; set; }
    public string? ConfirmedByAccount { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public string? ConfirmNote { get; set; }
}


/// <summary>
/// 報告全文的一列（風險／週檢／權限異動三種）。↔ lf_reports
///
/// 風險報告在 DB 裡因此是兩層：結構化層（lf_daily_records＋lf_top_issues＋…）供篩選、統計、
/// 排序與餵 AI context；全文層（本表的 <see cref="Content"/>）供使用者點開看完整報告，
/// 一字不差保留既有的 txt 版面。
/// </summary>
public class ReportRow
{
    public long ReportId { get; set; }

    /// <summary>主機 PK；0 代表主機尚未登記成功，改以 <see cref="HostName"/> 歸戶</summary>
    public long HostId { get; set; }

    public string HostName { get; set; } = string.Empty;

    /// <summary>報告所屬日期（不是產生時間；產生時間是 <see cref="CreatedAt"/>）</summary>
    public DateTime ReportDate { get; set; }

    /// <summary>報告種類，值域見 <see cref="LogForesight.Core.Persistence.ReportKinds"/></summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>風險等級，僅 daily_risk 有值</summary>
    public string? RiskLevel { get; set; }

    /// <summary>當日發現的類別串（如「儲存裝置+安全」），僅 daily_risk 有值</summary>
    public string? Categories { get; set; }

    /// <summary>既有檔名格式（如 2026-08-27_高風險_儲存裝置+安全.txt）——顯示與下載檔名用</summary>
    public string FileName { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    /// <summary>產生時間。**保留期清理依這一欄**，不是 <see cref="ReportDate"/></summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>PRTG device 結構鏡像。↔ lf_prtg_devices</summary>
public class PrtgDeviceRow
{
    public long Objid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string GroupPath { get; set; } = string.Empty;
    public string? Ip { get; set; }
    public string? Tags { get; set; }
    public string? Status { get; set; }
    public long? DependencyObjid { get; set; }
    public bool Paused { get; set; }
    public DateTime SyncedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>PRTG sensor 結構鏡像。↔ lf_prtg_sensors</summary>
public class PrtgSensorRow
{
    public long Objid { get; set; }
    public long DeviceObjid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SensorType { get; set; } = string.Empty;
    public string? Tags { get; set; }
    public string? Unit { get; set; }
    public string? Status { get; set; }
    public string? ThresholdsJson { get; set; }
    public long? DependencyObjid { get; set; }
    public bool Paused { get; set; }
    /// <summary>sensor 語意分類欄位，每日結構同步後依 type 對照表自動填入 null 者（category_source=auto），人工值不覆蓋。</summary>
    public string? Category { get; set; }
    /// <summary>sensor 語意分類來源（auto／人工）；每日結構同步後依 type 對照表自動填入 null 者（category_source=auto），人工值不覆蓋。</summary>
    public string? CategorySource { get; set; }
    public DateTime SyncedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>PRTG sensor 狀態變更與訊息。↔ lf_prtg_state_changes</summary>
public class PrtgStateChangeRow
{
    public long Id { get; set; }
    public long SensorObjid { get; set; }
    /// <summary>狀態變更時間（本地時間）</summary>
    public DateTime ChangedAt { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? PrevStatus { get; set; }
    public string? Message { get; set; }
    public string Quality { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>PRTG hourly 聚合數值。↔ lf_prtg_values</summary>
public class PrtgValueRow
{
    public long Id { get; set; }
    public long SensorObjid { get; set; }
    /// <summary>小時起點（本地時間）</summary>
    public DateTime PeriodStart { get; set; }
    public double? AvgValue { get; set; }
    public double? MinValue { get; set; }
    public double? MaxValue { get; set; }
    public double? Coverage { get; set; }
    public string Quality { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>Durable scope purge acceptance and progress; each batch updates this row in the delete transaction.</summary>
public class PrtgScopePurgeJobRow
{
    public string JobId { get; set; } = string.Empty;
    public long ActorId { get; set; }
    public string? ParentJobId { get; set; }
    public string? PreviousJobId { get; set; }
    public string Source { get; set; } = "manual";
    public string Status { get; set; } = "accepted";
    /// <summary>Non-null only while this job owns the global purge slot; a unique index enforces cross-process exclusion.</summary>
    public string? ActiveOwner { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public string KeepSetJson { get; set; } = "[]";
    public string CandidateSensorIdsJson { get; set; } = "[]";
    public string? ScopeFenceJson { get; set; }
    public string ScopeFingerprint { get; set; } = string.Empty;
    public DateTime AcceptedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public long ValuesWatermark { get; set; }
    public long StateChangesWatermark { get; set; }
    public long ValuesCursor { get; set; }
    public long StateChangesCursor { get; set; }
    public long CandidateValues { get; set; }
    public long CandidateStateChanges { get; set; }
    public long DeletedValues { get; set; }
    public long DeletedStateChanges { get; set; }
    public long RemainingValues { get; set; }
    public long RemainingStateChanges { get; set; }
    public long OtherwiseRemovedValues { get; set; }
    public long OtherwiseRemovedStateChanges { get; set; }
    public bool CountsReconciled { get; set; }
    public int MonitoredDevices { get; set; }
    public long PermissionRevision { get; set; }
    public string? AuthFingerprint { get; set; }
    public string? StopReason { get; set; }
    public long Revision { get; set; }
}

/// <summary>PRTG sampled 整批寫入的冪等識別。↔ lf_prtg_sampled_batches</summary>
public class PrtgSampledBatchRow
{
    public string BatchId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// PRTG 數值補抓的詢問紀錄：每個 sensor 日最後一次詢問 PRTG 的結果。↔ lf_prtg_value_fill_attempts
/// 本站台的作業狀態，不是量測資料，不進診斷資料傳輸。
/// </summary>
public class PrtgValueFillAttemptRow
{
    public long SensorObjid { get; set; }
    /// <summary>資料日（本機時間 00:00）</summary>
    public DateTime Day { get; set; }
    /// <summary>詢問時刻（本機時間）</summary>
    public DateTime AskedAt { get; set; }
    /// <summary>見 <see cref="PrtgFillAttemptResults"/></summary>
    public string Result { get; set; } = string.Empty;
    /// <summary>詢問時該日是否已全日結算</summary>
    public bool DaySettled { get; set; }
    public int UsableBefore { get; set; }
    public int UsableAfter { get; set; }
}

/// <summary>PRTG 主機對應按日。↔ lf_prtg_host_map</summary>
public class PrtgHostMapRow
{
    public DateTime MapDate { get; set; }
    public long DeviceObjid { get; set; }
    public string? Ip { get; set; }
    public long? HostId { get; set; }
    public string? HostName { get; set; }
    public string MapStatus { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>PRTG 人工主機對應（長期有效，不按日）。↔ lf_prtg_manual_map</summary>
public class PrtgManualMapRow
{
    public long DeviceObjid { get; set; }
    public long HostId { get; set; }
    public string? CreatedBy { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>PRTG IP 排除清單（長期有效，不按日）。↔ lf_prtg_ip_excludes</summary>
public class PrtgIpExcludeRow
{
    public string Ip { get; set; } = string.Empty;   // 主鍵
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}
