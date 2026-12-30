using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using LogForesight.Web.Controllers.Api;
using LogForesight.Core.Analysis;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 規則維護（docs/WEB-SPEC.md §9.7）。
///
/// 釘住 2026-07-21 定案的四層保護：builtin 可停用、可修改、**不可刪除**、可回復預設；
/// custom 全權。以及「儲存前驗證擋壞資料」——把規則驗證（RuleValidator）內建進儲存路徑。
/// </summary>
public class RuleAdminServiceTests
{
    private readonly FakeRuleStore _rules = new();
    private readonly FakeRuleSeedStore _seeds = new();
    private readonly FakeSuppressionStore _suppressions = new();
    private readonly FakeUserStore _users = new();
    private readonly RecordingAuditService _audit = new();
    private readonly FakeHostGroupStore _hostGroups = new();
    private readonly FakeHostStore _hosts = new();
    private readonly FakeIssueAggregateQuery _issueAggregateQuery = new();

    private const string BuiltinId = "builtin-disk-153";

    public RuleAdminServiceTests()
    {
        var builtin = new KnownIssueRule
        {
            Id = BuiltinId,
            Origin = "builtin",
            Enabled = true,
            SourcePattern = "disk",
            EventIds = new[] { 153 },
            Category = IssueCategory.Storage,
            Severity = IssueSeverity.Critical,
            Description = "磁碟 I/O 錯誤",
            CountThreshold = 1,
            PlainExplanation = "硬碟可能即將故障",
            Impact = "資料遺失風險",
            LikelyCauses = new[] { "磁區損壞" },
            NextSteps = new[] { "更換硬碟" }
        };

        _rules.Content = new RuleFileContent { SeedVersion = 1, Rules = new List<KnownIssueRule> { builtin } };
        _seeds.Sync(new[] { builtin }, seedVersion: 1);
    }

    private RuleAdminService Create() =>
        new(_rules, _seeds, _suppressions, _users, FakeCurrentUser.WithCapabilities(Capability.Maintain), _audit, _hostGroups,
            _hosts, _issueAggregateQuery, visibility: new FixedVisibilityService(_hosts.GetAll().Select(h => h.HostId)));

    /// <summary>編輯既有規則要帶開啟編輯時讀到的版本（第 81 輪批次 M）；測試以目前清單的版本代表「剛開啟編輯」</summary>
    private static string VersionOf(RuleAdminService service, string id) =>
        service.GetRules().Single(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)).Version;

    private static SaveRuleRequest ValidRequest(string id = "custom-test") => new()
    {
        Id = id,
        Enabled = true,
        SourcePattern = "MyApp",
        EventIds = new List<int> { 9001 },
        Category = "Service",
        Severity = "Medium",
        Description = "自訂應用程式錯誤",
        CountThreshold = 3,
        PlainExplanation = "應用程式發生錯誤",
        Impact = "服務可能中斷",
        LikelyCauses = new List<string> { "設定錯誤" },
        NextSteps = new List<string> { "檢查設定檔" }
    };

    // ── 種子升級：v11 → v12（新增 Eventlog 來源的 1102 規則） ───────────────

    [Fact]
    public void 種子v11升級到v12_提示升級且套用後多出Eventlog1102規則_既有自訂不變()
    {
        const string newId = "builtin-security-audit-log-cleared-1102-eventlog";
        const string oldId = "builtin-security-audit-log-cleared-1102";
        var v11 = KnownIssueSeed.CreateRules().Where(r => r.Id != newId).ToList();
        _seeds.Sync(v11, seedVersion: 11);
        var customized = KnownIssueSeed.CreateRules().Where(r => r.Id != newId).ToList();
        var oldIndex = customized.FindIndex(r => r.Id == oldId);
        customized[oldIndex] = customized[oldIndex].CloneForSeedOverwrite(enabled: false); // 站台自訂：停用舊樣式那條
        _rules.Content = new RuleFileContent { SeedVersion = 11, Rules = customized };
        var service = Create();

        var status = service.GetImportStatus();
        Assert.True(status.HasUpdate);
        Assert.Equal(11, status.CurrentSeedVersion);
        Assert.Equal(KnownIssueSeed.Version, status.LatestSeedVersion);

        var result = service.ApplyImport(overwriteBuiltin: false);

        Assert.Equal(1, result.Added);
        var rules = _rules.Content.Rules;
        var added = Assert.Single(rules, r => r.Id == newId);
        Assert.Equal("Eventlog", added.SourcePattern);
        Assert.False(rules.Single(r => r.Id == oldId).Enabled);
    }

    // ── 四層保護 ─────────────────────────────────────────────────────────────

    [Fact]
    public void builtin規則_不可刪除()
    {
        var ex = Assert.Throws<DomainException>(() => Create().DeleteRule(BuiltinId));

        Assert.Contains("內建規則", ex.Message);
        Assert.Contains("停用", ex.Message);
        Assert.Single(_rules.Content.Rules);
    }

    [Fact]
    public void custom規則_可刪除()
    {
        var service = Create();
        service.SaveRule(ValidRequest());

        service.DeleteRule("custom-test");

        Assert.DoesNotContain(_rules.Content.Rules, r => r.Id == "custom-test");
    }

    [Fact]
    public void 刪除custom規則_連同抑制設定一併清除()
    {
        var service = Create();
        service.SaveRule(ValidRequest());
        service.AddSuppression("custom-test", new AddSuppressionRequest { Host = "SRV-01", Reason = "已知雜訊" });

        service.DeleteRule("custom-test");

        Assert.Empty(_suppressions.LoadAll());
    }

    [Fact]
    public void builtin規則_可停用且可再啟用()
    {
        var service = Create();

        service.SetEnabled(BuiltinId, false);
        Assert.False(_rules.Content.Rules.Single().Enabled);

        service.SetEnabled(BuiltinId, true);
        Assert.True(_rules.Content.Rules.Single().Enabled);
    }

    [Fact]
    public void RulesApi無法繞過磁碟規則啟用閘門()
    {
        var diskRule = new KnownIssueRule
        {
            Id = "builtin-disk-free-trend", Origin = "builtin", Enabled = false, Platform = "prtg",
            PrtgRuleCode = "disk_free_trend", PrtgSensorCategory = "disk",
            PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional,
            Category = IssueCategory.Storage, Severity = IssueSeverity.Medium,
            Description = "disk trend", CountThreshold = 1
        };
        _rules.Content.Rules.Add(diskRule);
        var controller = new RulesController(Create());

        var ex = Assert.Throws<DomainException>(() => controller.SetEnabled(diskRule.Id,
            new SetRuleEnabledRequest { Enabled = true }));

        Assert.Contains("無法啟用", ex.Message);
        Assert.False(_rules.Content.Rules.Single(r => r.Id == diskRule.Id).Enabled);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 已啟用磁碟規則編輯時仍重新檢查就緒資格()
    {
        var diskRule = new KnownIssueRule
        {
            Id = "builtin-disk-free-trend", Origin = "builtin", Enabled = true, Platform = "prtg",
            PrtgRuleCode = "disk_free_trend", PrtgSensorCategory = "disk",
            PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional,
            Category = IssueCategory.Storage, Severity = IssueSeverity.Medium,
            Description = "disk trend", CountThreshold = 1,
            PlainExplanation = "磁碟可用空間持續下降。", Impact = "可能耗盡。",
            LikelyCauses = new[] { "容量不足" }, NextSteps = new[] { "確認磁碟容量" }
        };
        _rules.Content.Rules.Add(diskRule);
        var request = new SaveRuleRequest
        {
            Id = diskRule.Id, Enabled = true, Platform = "prtg", PrtgRuleCode = "disk_free_trend",
            PrtgSensorCategory = "disk", PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional,
            Category = "Storage", Severity = "Medium", Description = "updated disk trend", CountThreshold = 1,
            PlainExplanation = "磁碟可用空間持續下降。", Impact = "可能耗盡。",
            LikelyCauses = new() { "容量不足" }, NextSteps = new() { "確認磁碟容量" }
        };

        Assert.Throws<DomainException>(() => Create().SaveRule(request));

        Assert.Equal("disk trend", _rules.Content.Rules.Single(r => r.Id == diskRule.Id).Description);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 草稿預覽沒有評估服務時失敗且不寫規則或稽核()
    {
        _hosts.Upsert(new WebHost { HostName = "preview-scope", Active = true });
        var before = _rules.Content.Rules.Select(r => r.Id).ToArray();
        var request = new DiskTrendRulePreviewRequest
        {
            FromDate = DateOnly.FromDateTime(DateTime.Today.AddDays(-1)),
            ThroughDate = DateOnly.FromDateTime(DateTime.Today.AddDays(-1)),
            Rule = new SaveRuleRequest { Id = "draft", Platform = "prtg", PrtgRuleCode = "disk_free_trend", PrtgSensorCategory = "disk" }
        };

        Assert.Throws<DomainException>(() => Create().PreviewDiskTrend(request));

        Assert.Equal(before, _rules.Content.Rules.Select(r => r.Id));
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 草稿預覽唯讀評估且不新增規則或稽核事件()
    {
        using var fx = new EfSqliteFixture();
        var initialRules = KnownIssueSeed.CreateRules();
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = KnownIssueSeed.Version, Rules = initialRules } };
        var seedStore = new FakeRuleSeedStore();
        seedStore.Sync(initialRules, KnownIssueSeed.Version);
        var audit = new RecordingAuditService();
        var settings = new FakeSystemSettingsStore();
        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostId = 1, HostName = "preview-host", Active = true });
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var service = new RuleAdminService(ruleStore, seedStore, new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), audit, new FakeHostGroupStore(), hosts,
            new FakeIssueAggregateQuery(), assessment, settings, new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));
        var request = new DiskTrendRulePreviewRequest
        {
            FromDate = DateOnly.FromDateTime(DateTime.Today.AddDays(-1)),
            ThroughDate = DateOnly.FromDateTime(DateTime.Today.AddDays(-1)),
            Rule = new SaveRuleRequest
            {
                Id = "custom-disk-preview", Enabled = false, Platform = "prtg", PrtgRuleCode = "disk_free_trend",
                PrtgSensorCategory = "disk", PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional,
                Category = "Storage", Severity = "High", Description = "preview only", CountThreshold = 1,
                PlainExplanation = "磁碟可用空間持續下降。", Impact = "可能耗盡。",
                LikelyCauses = new() { "容量不足" }, NextSteps = new() { "確認磁碟容量" }
            }
        };
        var beforeRows = ruleStore.Content.Rules.Select(r => (r.Id, r.Enabled)).ToArray();

        var preview = service.PreviewDiskTrend(request);

        Assert.Empty(preview.Rows);
        Assert.Equal(0, preview.DateSensorAssessmentRowCount);
        Assert.Equal(0, preview.SuppressedCount);
        Assert.Contains("當前設定估計", preview.SuppressionEstimateNote);
        Assert.Contains("不含靜音／派工閘門", preview.SuppressionEstimateNote);
        Assert.Equal(beforeRows, ruleStore.Content.Rules.Select(r => (r.Id, r.Enabled)).ToArray());
        Assert.Empty(audit.Entries);
        using var db = fx.NewContext();
        Assert.Empty(db.PrtgValues);
        Assert.Empty(db.PrtgHostMaps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 草稿預覽有27個有效日但完成日明確無資料時標示資料不足且不命中(bool prewarning)
    {
        using var fx = new EfSqliteFixture();
        var previewDay = new DateOnly(2026, 9, 30);
        const long deviceId = 3101, sensorId = 4101;
        using (var db = fx.NewContext())
        {
            db.PrtgDevices.Add(new PrtgDeviceRow { Objid = deviceId });
            db.PrtgSensors.Add(new PrtgSensorRow { Objid = sensorId, DeviceObjid = deviceId,
                Category = PrtgSensorCategories.Disk, SensorType = "SNMP Disk Free", Name = "Disk C:" });
            for (var offset = -28; offset <= 0; offset++)
            {
                var date = previewDay.ToDateTime(TimeOnly.MinValue).AddDays(offset);
                db.PrtgHostMaps.Add(new PrtgHostMapRow { DeviceObjid = deviceId, MapDate = date.Date,
                    HostId = 1, MapStatus = PrtgMapStatus.Ok });
            }
            db.SaveChanges();
        }

        var prtgStore = new EfPrtgStore(fx.NewContext);
        var rows = new List<PrtgValueRow>();
        for (var offset = -27; offset <= -1; offset++)
        {
            var day = previewDay.ToDateTime(TimeOnly.MinValue).AddDays(offset);
            var dailyPercent = (prewarning ? 25 : 18) - offset;
            for (var hour = 0; hour < PrtgValueAssessment.MinDailyUsableHours; hour++)
                rows.Add(new PrtgValueRow { SensorObjid = sensorId, PeriodStart = day.AddHours(hour),
                    AvgValue = dailyPercent, Quality = PrtgDataQuality.Ok, CreatedAt = DateTime.UtcNow });
        }
        // 完成日當天只有 NoData 列：不算有效日。
        for (var hour = 0; hour < PrtgValueAssessment.MinDailyUsableHours; hour++)
            rows.Add(new PrtgValueRow { SensorObjid = sensorId,
                PeriodStart = previewDay.ToDateTime(TimeOnly.MinValue).AddHours(hour), Quality = PrtgDataQuality.NoData,
                Coverage = 0, CreatedAt = DateTime.UtcNow });
        prtgStore.UpsertValues(rows);

        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostName = "active", Active = true });
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.RetentionDays = 730; s.PrtgRetentionDays = 730; });
        var rules = KnownIssueSeed.CreateRules();
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = KnownIssueSeed.Version, Rules = rules } };
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var service = new RuleAdminService(ruleStore, new FakeRuleSeedStore(), new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), new RecordingAuditService(), new FakeHostGroupStore(),
            hosts, new FakeIssueAggregateQuery(), assessment, settings,
            new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));
        var request = new DiskTrendRulePreviewRequest
        {
            FromDate = previewDay, ThroughDate = previewDay,
            Rule = new SaveRuleRequest
            {
                Id = "stale-disk-preview", Enabled = false, Platform = "prtg", PrtgRuleCode = "disk_free_trend",
                PrtgSensorCategory = "disk", PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional,
                Category = "Storage", Severity = "High", Description = "preview", CountThreshold = 1,
                PlainExplanation = "磁碟趨勢", Impact = "可能耗盡", LikelyCauses = new() { "容量不足" },
                NextSteps = new() { "檢查磁碟" }
            }
        };

        var preview = service.PreviewDiskTrend(request);

        var row = Assert.Single(preview.Rows);
        Assert.Equal(27, row.ValidDayCount);
        Assert.Equal(27 * PrtgValueAssessment.MinDailyUsableHours, row.UsableHours);
        Assert.False(row.DataReady);
        Assert.True(row.SemanticReady);
        Assert.False(row.Eligible);
        Assert.False(row.WouldHit);
        Assert.Equal(nameof(PrtgValueReason.InsufficientDays), row.ExclusionReason);
        Assert.Equal(0, preview.HitCount);
        Assert.Equal(0, preview.UniqueHitHostCount);
        Assert.Equal(0, preview.UnsuppressedHitRowCount);
        Assert.Equal(0, preview.SuppressedCount);
        Assert.Empty(preview.SampleHits);
    }

    [Fact]
    public void 長窗口預覽跨assessment批次與日期時offset不漏列不重複()
    {
        using var fx = new EfSqliteFixture();
        var today = DateTime.Today;
        using (var db = fx.NewContext())
        {
            for (var i = 0; i < 6; i++)
            {
                var deviceId = 3000 + i;
                db.PrtgDevices.Add(new PrtgDeviceRow { Objid = deviceId });
                db.PrtgSensors.Add(new PrtgSensorRow { Objid = 4000 + i, DeviceObjid = deviceId,
                    Category = PrtgSensorCategories.Disk, SensorType = "snmpdiskfree", Name = $"disk-{i}" });
                // 歷史試算只讀當時已存在的對應；每 20 天留一筆，涵蓋 30 天回看窗口。
                foreach (var offset in new[] { -36, -16, -1 })
                    db.PrtgHostMaps.Add(new PrtgHostMapRow { DeviceObjid = deviceId, MapDate = today.AddDays(offset),
                        HostId = 1, MapStatus = PrtgMapStatus.Ok });
            }
            db.SaveChanges();
        }
        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostName = "active", Active = true });
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.RetentionDays = 730; s.PrtgRetentionDays = 730; });
        var seedRules = KnownIssueSeed.CreateRules();
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = KnownIssueSeed.Version, Rules = seedRules } };
        var seeds = new FakeRuleSeedStore();
        seeds.Sync(seedRules, KnownIssueSeed.Version);
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var service = new RuleAdminService(ruleStore, seeds, new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), new RecordingAuditService(), new FakeHostGroupStore(),
            hosts, new FakeIssueAggregateQuery(), assessment, settings,
            new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));
        var request = new DiskTrendRulePreviewRequest
        {
            FromDate = DateOnly.FromDateTime(today.AddDays(-36)), ThroughDate = DateOnly.FromDateTime(today.AddDays(-1)),
            Offset = 4, Limit = 5,
            Rule = new SaveRuleRequest
            {
                Id = "long-window-preview", Enabled = false, Platform = "prtg", PrtgRuleCode = "disk_free_trend",
                PrtgSensorCategory = "disk", PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional with { RecentWindowDays = 730 },
                Category = "Storage", Severity = "High", Description = "preview", CountThreshold = 1,
                PlainExplanation = "磁碟趨勢", Impact = "可能耗盡", LikelyCauses = new() { "容量不足" }, NextSteps = new() { "檢查磁碟" }
            }
        };

        var page = service.PreviewDiskTrend(request);

        Assert.Equal(216, page.DateSensorAssessmentRowCount);
        Assert.True(page.HasMore);
        Assert.Equal(new[] { 4004L, 4005L, 4000L, 4001L, 4002L }, page.Rows.Select(r => r.SensorObjid));
        Assert.Equal(new[] { today.AddDays(-36), today.AddDays(-36), today.AddDays(-35), today.AddDays(-35), today.AddDays(-35) }
            .Select(DateOnly.FromDateTime), page.Rows.Select(r => r.CompletedDate));
    }

    [Fact]
    public void 三十六日單一磁碟候選可預覽且超過七百三十日拒絕()
    {
        using var fx = new EfSqliteFixture();
        var today = DateOnly.FromDateTime(DateTime.Today);
        const long deviceId = 3301, sensorId = 4301;
        using (var db = fx.NewContext())
        {
            db.PrtgDevices.Add(new PrtgDeviceRow { Objid = deviceId });
            db.PrtgSensors.Add(new PrtgSensorRow { Objid = sensorId, DeviceObjid = deviceId,
                Category = PrtgSensorCategories.Disk, SensorType = "snmpdiskfree", Name = "Disk C:" });
            foreach (var offset in new[] { -36, -16, -1 })
                db.PrtgHostMaps.Add(new PrtgHostMapRow { DeviceObjid = deviceId,
                    MapDate = today.AddDays(offset).ToDateTime(TimeOnly.MinValue), HostId = 1, MapStatus = PrtgMapStatus.Ok });
            db.SaveChanges();
        }
        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostName = "disk-host", Active = true });
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.RetentionDays = 730; s.PrtgRetentionDays = 730; });
        var rules = KnownIssueSeed.CreateRules();
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = KnownIssueSeed.Version, Rules = rules } };
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var service = new RuleAdminService(ruleStore, new FakeRuleSeedStore(), new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), new RecordingAuditService(), new FakeHostGroupStore(),
            hosts, new FakeIssueAggregateQuery(), assessment, settings,
            new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));
        var request = new DiskTrendRulePreviewRequest
        {
            FromDate = today.AddDays(-36), ThroughDate = today.AddDays(-1), Limit = 1,
            Rule = new SaveRuleRequest
            {
                Id = "custom-36-day-preview", Enabled = false, Platform = "prtg", PrtgRuleCode = "disk_free_trend",
                PrtgSensorCategory = "disk", PrtgDiskTrendThresholds = PrtgDiskTrendThresholds.Provisional with { RecentWindowDays = 36 },
                Category = "Storage", Severity = "High", Description = "長窗口試算", CountThreshold = 1,
                PlainExplanation = "磁碟趨勢", Impact = "可能耗盡", LikelyCauses = new() { "容量不足" },
                NextSteps = new() { "檢查磁碟" }
            }
        };

        var preview = service.PreviewDiskTrend(request);

        Assert.Equal(36, preview.ThroughDate.DayNumber - preview.FromDate.DayNumber + 1);
        Assert.Equal(36, preview.DateSensorAssessmentRowCount);
        Assert.Equal(sensorId, Assert.Single(preview.Rows).SensorObjid);

        using (var db = fx.NewContext())
            db.PrtgHostMaps.Where(m => m.MapDate < today.AddDays(-1).ToDateTime(TimeOnly.MinValue)).ExecuteDelete();
        request.ThroughDate = today.AddDays(-36);
        // 該日之前沒有對應時沿用之後最早一份（昨天那份，docs/PRTG-SPEC.md §4）
        var pastBorrowingLater = service.PreviewDiskTrend(request);
        Assert.Equal(1, pastBorrowingLater.DateSensorAssessmentRowCount);

        // 完全沒有任何對應時才是 0
        using (var db = fx.NewContext())
            db.PrtgHostMaps.ExecuteDelete();
        var withoutAnyMapping = service.PreviewDiskTrend(request);
        Assert.Equal(0, withoutAnyMapping.DateSensorAssessmentRowCount);

        request.ThroughDate = today.AddDays(-1);
        request.FromDate = today.AddDays(-731);
        Assert.Throws<DomainException>(() => service.PreviewDiskTrend(request));
    }

    /// <summary>「已修改」徽章指內容被改過；只停用/啟用不該掛上它——
    /// 那會讓人誤以為程式改版時這條需要人工比對差異</summary>
    [Fact]
    public void 只停用builtin_不標記為已修改()
    {
        var service = Create();

        service.SetEnabled(BuiltinId, false);

        var rule = service.GetRules().Single(r => r.Id == BuiltinId);
        Assert.False(rule.IsModified);
        Assert.False(rule.Enabled);
    }

    [Fact]
    public void builtin規則_可修改並標記已修改()
    {
        var service = Create();
        var request = ValidRequest(BuiltinId);
        request.Description = "改過的說明";

        request.Version = VersionOf(service, BuiltinId);
        var result = service.SaveRule(request);

        Assert.True(result.IsModified);
        Assert.Equal("改過的說明", _rules.Content.Rules.Single().Description);
        // Origin 不可被修改——它決定這條規則會不會被「內建規則升級」覆寫
        Assert.Equal("builtin", _rules.Content.Rules.Single().Origin);
    }

    [Fact]
    public void 回復預設_還原內容()
    {
        var service = Create();
        var request = ValidRequest(BuiltinId);
        request.Description = "改壞的說明";
        request.SourcePattern = "wrong";
        request.Version = VersionOf(service, BuiltinId);
        service.SaveRule(request);

        service.RestoreSeed(BuiltinId);

        var restored = _rules.Content.Rules.Single();
        Assert.Equal("磁碟 I/O 錯誤", restored.Description);
        Assert.Equal("disk", restored.SourcePattern);
        Assert.False(restored.ModifiedAt.HasValue);
    }

    /// <summary>
    /// docs/archive/HISTORY.md #1（B1 三級化）：原廠鏡像是**批次啟動時**才同步的，站台升級後到
    /// 下一次批次執行之間，鏡像裡仍是三級化之前的 Severity=Critical 快照（本測試 fixture 正是這個狀態）。
    /// 回復預設必須把它正規化為 High＋ElevatesDayRisk——否則不只是嚴重度顯示不出中文名，
    /// **旗標消失會讓這條規則從此不再把當天判定為高風險日**，是靜默的行為降級。
    /// </summary>
    [Fact]
    public void 回復預設_舊版鏡像的Critical正規化為High加重大旗標()
    {
        var service = Create();
        var request = ValidRequest(BuiltinId);
        request.Description = "改壞的說明";
        request.Version = VersionOf(service, BuiltinId);
        service.SaveRule(request);

        service.RestoreSeed(BuiltinId);

        var restored = _rules.Content.Rules.Single();
        Assert.Equal(IssueSeverity.High, restored.Severity);
        Assert.True(restored.ElevatesDayRisk);
    }

    /// <summary>回復內容不等於重新啟用——沿用 --overwrite-builtin 的既有語意，停用不會被悄悄打開</summary>
    [Fact]
    public void 回復預設_保留使用者的停用設定()
    {
        var service = Create();
        service.SetEnabled(BuiltinId, false);

        service.RestoreSeed(BuiltinId);

        Assert.False(_rules.Content.Rules.Single().Enabled);
    }

    [Fact]
    public void 回復預設_預覽列出欄位差異()
    {
        var service = Create();
        var request = ValidRequest(BuiltinId);
        request.Description = "改過的說明";
        request.Version = VersionOf(service, BuiltinId);
        service.SaveRule(request);

        var preview = service.PreviewRestore(BuiltinId);

        Assert.Contains(preview.Differences, d => d.Field == "說明" && d.Seed == "磁碟 I/O 錯誤");
    }

    [Fact]
    public void custom規則_沒有預設可回復()
    {
        var service = Create();
        service.SaveRule(ValidRequest());

        var ex = Assert.Throws<DomainException>(() => service.RestoreSeed("custom-test"));
        Assert.Contains("自訂規則", ex.Message);
    }

    // ── 儲存前驗證 ───────────────────────────────────────────────────────────

    [Fact]
    public void 新規則Id未以custom開頭_被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().SaveRule(ValidRequest("builtin-fake")));

        Assert.Contains("custom-", ex.Message);
    }

    [Fact]
    public void 缺少必要欄位_驗證不通過且不寫入()
    {
        var request = ValidRequest();
        request.SourcePattern = "";

        var validation = Create().ValidateRule(request);
        Assert.False(validation.IsValid);
        Assert.NotEmpty(validation.Errors);

        Assert.Throws<DomainException>(() => Create().SaveRule(request));
        Assert.DoesNotContain(_rules.Content.Rules, r => r.Id == "custom-test");
    }

    [Fact]
    public void 未知類別_被拒()
    {
        var request = ValidRequest();
        request.Category = "NotACategory";

        var ex = Assert.Throws<DomainException>(() => Create().SaveRule(request));
        Assert.Contains("類別", ex.Message);
    }

    [Fact]
    public void 合格規則_驗證通過()
    {
        var validation = Create().ValidateRule(ValidRequest());

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Errors);
    }

    [Fact]
    public void 儲存合格規則_寫入並留下稽核()
    {
        Create().SaveRule(ValidRequest());

        Assert.Contains(_rules.Content.Rules, r => r.Id == "custom-test");
        Assert.Contains(_audit.Entries, e => e.Action == AuditActions.RuleCreate);
    }

    // ── 抑制 ─────────────────────────────────────────────────────────────────

    [Fact]
    public void 新增抑制_需填原因()
    {
        var ex = Assert.Throws<DomainException>(() =>
            Create().AddSuppression(BuiltinId, new AddSuppressionRequest { Host = "SRV-01", Reason = "  " }));

        Assert.Contains("原因", ex.Message);
    }

    [Fact]
    public void 同規則同主機重複抑制_覆寫而非累積()
    {
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Host = "SRV-01", Reason = "第一次" });
        var first = Assert.Single(service.GetSuppressions()).CreatedAt;
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Host = "SRV-01", Reason = "第二次", ReplacesCreatedAt = first });

        var all = _suppressions.LoadAll();
        Assert.Single(all);
        Assert.Equal("第二次", all[0].Reason);
    }

    // ── 重新建立同一個抑制：舊筆要帶對建立時間才取代 ─────────────────────────

    private static AddSuppressionRequest SiteRequest(string reason, int? days = null, DateTime? replaces = null) =>
        new() { Scope = SuppressionScopes.Site, Reason = reason, Days = days, ReplacesCreatedAt = replaces };

    private static RuleSuppression SiteSuppression(string reason, DateTime? expiresAt = null, string ruleId = BuiltinId) =>
        new() { RuleId = ruleId, Scope = SuppressionScopes.Site, Reason = reason, SuppressedBy = "old-user", CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5), ExpiresAt = expiresAt };

    private RuleAdminService CreateAt(DateTime localNow, ISuppressionStore? suppressions = null) =>
        new(_rules, _seeds, suppressions ?? _suppressions, _users, FakeCurrentUser.WithCapabilities(Capability.Maintain), _audit, _hostGroups,
            _hosts, _issueAggregateQuery, visibility: new FixedVisibilityService(Array.Empty<long>()), clock: new LocalClock(localNow));

    private sealed class LocalClock(DateTime localNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(localNow, DateTimeKind.Unspecified), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public void 新增撞到未到期的舊抑制_回衝突並寫出原因期限建立人_舊筆不變()
    {
        _suppressions.SaveAll([SiteSuppression("舊原因", DateTime.Today.AddDays(90))]);

        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(BuiltinId, SiteRequest("新原因", 3)));

        Assert.Equal(ApiErrorCodes.Conflict, ex.Code);
        Assert.Contains($"舊原因，有效到 {DateTime.Today.AddDays(89):yyyy-MM-dd}（old-user 建立）", ex.Message);
        Assert.Equal("舊原因", Assert.Single(_suppressions.LoadAll()).Reason);
        Assert.DoesNotContain(_audit.Entries, e => e.Action == AuditActions.SuppressAdd);
    }

    [Fact]
    public void 帶現有那筆的建立時間_取代成新的()
    {
        var old = SiteSuppression("舊原因", DateTime.Today.AddDays(90));
        _suppressions.SaveAll([old]);

        Create().AddSuppression(BuiltinId, SiteRequest("新原因", 3, old.CreatedAt));

        Assert.Equal("新原因", Assert.Single(_suppressions.LoadAll()).Reason);
    }

    [Fact]
    public void 看到的那筆已被換掉_回衝突_現有那筆不變()
    {
        _suppressions.SaveAll([SiteSuppression("別人換上的")]);

        var ex = Assert.Throws<DomainException>(() =>
            Create().AddSuppression(BuiltinId, SiteRequest("新原因", 3, new DateTime(2025, 12, 31))));

        Assert.Equal(ApiErrorCodes.Conflict, ex.Code);
        Assert.Contains("別人換上的，沒有到期日", ex.Message);
        Assert.Equal("別人換上的", Assert.Single(_suppressions.LoadAll()).Reason);
    }

    [Fact]
    public void 要取代的那筆已被解除_直接建立()
    {
        Create().AddSuppression(BuiltinId, SiteRequest("新原因", 3, new DateTime(2026, 1, 2)));

        Assert.Equal("新原因", Assert.Single(_suppressions.LoadAll()).Reason);
    }

    [Fact]
    public void 舊筆已到期_不帶建立時間也直接換掉()
    {
        _suppressions.SaveAll([SiteSuppression("舊", DateTime.Today)]);

        Create().AddSuppression(BuiltinId, SiteRequest("新原因", 3));

        Assert.Equal("新原因", Assert.Single(_suppressions.LoadAll()).Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void 抑制期限寫最後一個仍被抑制的日子_隔天標成已到期(int days)
    {
        var today = new DateTime(2026, 3, 10);
        CreateAt(today.AddHours(9)).AddSuppression(BuiltinId, SiteRequest("r", days));
        var last = today.AddDays(days - 1);

        var onLastDay = Assert.Single(CreateAt(last.AddHours(23).AddMinutes(59)).GetSuppressions());
        Assert.False(onLastDay.IsExpired);
        Assert.Equal(last, onLastDay.LastValidDate);
        Assert.Contains($"有效到 {last:yyyy-MM-dd}", onLastDay.Summary);
        Assert.Empty(SuppressionFilter.ExpiredForHost(_suppressions.LoadAll(), "SRV-01", new HashSet<long>(), last.AddHours(23)));

        Assert.True(Assert.Single(CreateAt(last.AddDays(1)).GetSuppressions()).IsExpired);
        Assert.Single(SuppressionFilter.ExpiredForHost(_suppressions.LoadAll(), "SRV-01", new HashSet<long>(), last.AddDays(1)));
    }

    [Fact]
    public void 取代抑制_稽核寫取代並帶舊原因期限建立人()
    {
        var old = SiteSuppression("舊原因XYZ", DateTime.Today.AddDays(90));
        _suppressions.SaveAll([old]);

        Create().AddSuppression(BuiltinId, SiteRequest("新原因", 3, old.CreatedAt));

        var entry = _audit.Entries.Single(e => e.Action == AuditActions.SuppressAdd);
        Assert.StartsWith("取代抑制", entry.Summary);
        var previous = System.Text.Json.JsonDocument.Parse(entry.DetailJson!).RootElement.GetProperty("Previous");
        Assert.Equal("舊原因XYZ", previous.GetProperty("Reason").GetString());
        Assert.Equal("old-user", previous.GetProperty("SuppressedBy").GetString());
        Assert.Equal(DateTime.Today.AddDays(89).ToString("yyyy-MM-dd"), previous.GetProperty("LastValidDay").GetString());
    }

    [Fact]
    public void 建立抑制途中別人解除了另一筆_兩個動作都生效()
    {
        var store = new InterleavingSuppressionStore();
        store.Inner.SaveAll([SiteSuppression("r", ruleId: "other")]);
        store.OtherWriter = inner => inner.SaveAll([]);

        CreateAt(DateTime.Now, store).AddSuppression(BuiltinId, SiteRequest("新"));

        Assert.Equal(BuiltinId, Assert.Single(store.Inner.LoadAll()).RuleId);
    }

    [Fact]
    public void 解除抑制途中別人建立了另一筆_兩個動作都生效()
    {
        var store = new InterleavingSuppressionStore();
        store.Inner.SaveAll([SiteSuppression("r")]);
        store.OtherWriter = inner => inner.SaveAll([.. inner.LoadAll(), SiteSuppression("別人的", ruleId: "other")]);

        CreateAt(DateTime.Now, store).RemoveSuppression(BuiltinId, SuppressionScopes.Site, null, null);

        Assert.Equal("other", Assert.Single(store.Inner.LoadAll()).RuleId);
    }

    [Fact]
    public void 包了靜音合成的抑制來源就地更新_合成的靜音不會寫進清單()
    {
        var owners = new FakeIssueOwnerStore();
        owners.Upsert(new IssueProfile
        {
            SourceName = "disk", EventId = 7,
            Mutes = [new MuteInterval { From = DateTime.Today, To = DateTime.Today.AddDays(1), Reason = "靜音", ByAccount = "a" }]
        });
        var store = new MuteAwareSuppressionStore(_suppressions, owners);
        Assert.Single(store.LoadAll());

        CreateAt(DateTime.Now, store).AddSuppression(BuiltinId, SiteRequest("新"));

        Assert.Equal(SuppressionTargetTypes.Rule, Assert.Single(_suppressions.LoadAll()).TargetType);
    }

    /// <summary>在「讀」與「寫」之間插入另一個人的動作：整份讀出再整份寫回會蓋掉它。</summary>
    private sealed class InterleavingSuppressionStore : ISuppressionStore
    {
        public readonly FakeSuppressionStore Inner = new();
        public Action<FakeSuppressionStore>? OtherWriter;
        public string Location => "x";

        private void Fire()
        {
            var writer = OtherWriter;
            OtherWriter = null;
            writer?.Invoke(Inner);
        }

        public List<RuleSuppression> LoadAll()
        {
            var snapshot = Inner.LoadAll();
            Fire();
            return snapshot;
        }

        public void SaveAll(List<RuleSuppression> suppressions) => Inner.SaveAll(suppressions);

        public T Update<T>(Func<List<RuleSuppression>, T> mutate)
        {
            Fire();
            return Inner.Update(mutate);
        }
    }

    [Fact]
    public void 抑制稽核_說明語意邊界()
    {
        Create().AddSuppression(BuiltinId, new AddSuppressionRequest
        { Host = "SRV-01", Reason = "MyApp 重啟屬正常", Days = 30 });

        var entry = _audit.Entries.Single(e => e.Action == AuditActions.SuppressAdd);
        Assert.Contains("只關掉通知", entry.Summary);
        Assert.Contains("照常聚合", entry.Summary);
    }

    [Fact]
    public void 解除不存在的抑制_回報找不到()
    {
        var ex = Assert.Throws<DomainException>(() =>
            Create().RemoveSuppression(BuiltinId, SuppressionScopes.Host, "SRV-99", null));

        Assert.Equal(ApiErrorCodes.NotFound, ex.Code);
    }

    // ── 抑制範圍：Group／Site（回饋十三輪 F）───────────────────────────────────

    [Fact]
    public void 新增群組範圍抑制_成功且帶回群組名稱()
    {
        var group = _hostGroups.Upsert(new HostGroup { GroupName = "IIS 前端" });
        var service = Create();

        service.AddSuppression(BuiltinId, new AddSuppressionRequest
        { Scope = SuppressionScopes.Group, HostGroupId = group.GroupId, Reason = "整群組已知雜訊" });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal(SuppressionScopes.Group, dto.Scope);
        Assert.Equal(group.GroupId, dto.HostGroupId);
        Assert.Equal("IIS 前端", dto.HostGroupName);
        Assert.Equal(string.Empty, dto.Host);
    }

    [Fact]
    public void 新增群組範圍抑制_群組不存在時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(BuiltinId,
            new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = 999, Reason = "測試" }));

        Assert.Equal(ApiErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public void 新增群組範圍抑制_未選群組時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(BuiltinId,
            new AddSuppressionRequest { Scope = SuppressionScopes.Group, Reason = "測試" }));

        Assert.Contains("主機群組", ex.Message);
    }

    [Fact]
    public void 新增全站範圍抑制_成功且不須額外目標()
    {
        var service = Create();

        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Site, Reason = "全站已知雜訊" });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal(SuppressionScopes.Site, dto.Scope);
        Assert.Null(dto.HostGroupId);
        Assert.Equal(string.Empty, dto.Host);
    }

    [Fact]
    public void 同規則Host與Site範圍可並存_不互相覆寫()
    {
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "單台" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Site, Reason = "全站" });

        Assert.Equal(2, service.GetSuppressions().Count);
    }

    [Fact]
    public void 同規則同群組重複抑制_覆寫而非累積()
    {
        var group = _hostGroups.Upsert(new HostGroup { GroupName = "DB 伺服器" });
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group.GroupId, Reason = "第一次" });
        var first = Assert.Single(service.GetSuppressions()).CreatedAt;
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group.GroupId, Reason = "第二次", ReplacesCreatedAt = first });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal("第二次", dto.Reason);
    }

    [Fact]
    public void 解除群組範圍抑制_成功()
    {
        var group = _hostGroups.Upsert(new HostGroup { GroupName = "DB 伺服器" });
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group.GroupId, Reason = "測試" });

        service.RemoveSuppression(BuiltinId, SuppressionScopes.Group, null, group.GroupId);

        Assert.Empty(service.GetSuppressions());
    }

    [Fact]
    public void 解除全站範圍抑制_成功()
    {
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Site, Reason = "測試" });

        service.RemoveSuppression(BuiltinId, SuppressionScopes.Site, null, null);

        Assert.Empty(service.GetSuppressions());
    }

    // ── 抑制目標四型（回饋十五輪 A-6）：Signature／Correlation／Volume ──────────────

    [Fact]
    public void 既有Rule路徑建立的抑制TargetType為Rule()
    {
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Host = "SRV-01", Reason = "既有路徑" });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal(SuppressionTargetTypes.Rule, dto.TargetType);
        Assert.Equal(BuiltinId, dto.RuleId);
    }

    [Fact]
    public void Signature目標_成功建立且帶回標籤與平台()
    {
        var service = Create();
        var key = IssueSignatureKey.For("Application", "MyNoisyApp", 1000, LogForesight.Core.Models.LogEntryType.Error);

        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Signature,
            SignatureKey = key,
            TargetLabel = "Application / MyNoisyApp EventId 1000",
            Scope = SuppressionScopes.Host,
            Host = "SRV-01",
            Reason = "已知雜訊，未命中規則"
        });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal(SuppressionTargetTypes.Signature, dto.TargetType);
        Assert.Equal(key, dto.SignatureKey);
        Assert.Equal("Application / MyNoisyApp EventId 1000", dto.TargetLabel);
        Assert.Equal(WebHost.OsWindows, dto.Platform);
        Assert.Equal(string.Empty, dto.RuleId);
    }

    [Fact]
    public void 規則編號尾端帶空白_視為同一條_不會存出兩條同編號規則()
    {
        var service = Create();
        service.SaveRule(ValidRequest("custom-dup"));
        var second = ValidRequest("custom-dup ");
        second.Version = VersionOf(service, "custom-dup");
        service.SaveRule(second);
        Assert.Single(service.GetRules(), r => r.Id == "custom-dup");
    }

    [Fact]
    public void 新增規則撞到既有編號_回編號已存在的驗證錯誤_不是版本衝突()
    {
        var service = Create();
        service.SaveRule(ValidRequest("custom-dup"));
        var again = ValidRequest("custom-dup");
        again.IsNew = true;

        var ex = Assert.Throws<DomainException>(() => service.SaveRule(again));

        Assert.Contains("已存在", ex.Message);
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
    }

    [Fact]
    public void 編輯既有規則沒帶版本_仍是版本衝突()
    {
        var service = Create();
        service.SaveRule(ValidRequest("custom-dup"));
        var edit = ValidRequest("custom-dup");   // IsNew=false、Version=null：編輯但沒帶版本

        Assert.Throws<ConcurrentUpdateException>(() => service.SaveRule(edit));
    }

    [Fact]
    public void 白名單外的平台被拒_不靜默改成windows()
    {
        var request = ValidRequest("custom-platform");
        request.Platform = "solaris";
        Assert.Contains("不支援的規則平台", Assert.Throws<DomainException>(() => Create().SaveRule(request)).Message);
    }

    [Fact]
    public void 規則的陣列欄位收到null_轉成空值_驗證不擲例外()
    {
        var rule = System.Text.Json.JsonSerializer.Deserialize<KnownIssueRule>(
            """{"Id":"custom-null","LikelyCauses":null,"NextSteps":null,"EventIds":null,"MessagePatterns":null,"ProgramPattern":null}""")!;
        Assert.Empty(rule.LikelyCauses);
        Assert.Empty(rule.EventIds);
        Assert.Equal(string.Empty, rule.ProgramPattern);
        var outcome = RuleValidator.Validate(new List<KnownIssueRule> { rule });
        Assert.Single(outcome.SkippedRules);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-3, false)]
    [InlineData(366, false)]
    [InlineData(1, true)]
    [InlineData(365, true)]
    public void 抑制天數_邊界兩側(int days, bool accepted)
    {
        var service = Create();
        var request = new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Signature,
            SignatureKey = IssueSignatureKey.For("Application", "App", 1000, LogForesight.Core.Models.LogEntryType.Error),
            TargetLabel = "Application / App EventId 1000", Scope = SuppressionScopes.Host, Host = "SRV-01",
            Reason = "測試", Days = days
        };
        if (accepted)
        {
            service.AddSuppression(request);
            Assert.Single(service.GetSuppressions());
        }
        else
        {
            Assert.Contains("抑制天數", Assert.Throws<DomainException>(() => service.AddSuppression(request)).Message);
            Assert.Empty(service.GetSuppressions());
        }
    }

    [Fact]
    public void Signature目標_缺簽章鍵時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Signature, TargetLabel = "測試", Host = "SRV-01", Reason = "測試"
        }));

        Assert.Contains("問題簽章", ex.Message);
    }

    [Fact]
    public void Signature目標_缺顯示名稱時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Signature, SignatureKey = "a|b|1|1", Host = "SRV-01", Reason = "測試"
        }));

        Assert.Contains("顯示名稱", ex.Message);
    }

    [Fact]
    public void Correlation目標_成功建立且平台依模式Id前綴推導()
    {
        var service = Create();

        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Correlation,
            CorrelationPatternId = CorrelationPatternIds.XdayBruteRdp,
            TargetLabel = "暴力破解→RDP 得手",
            Scope = SuppressionScopes.Host,
            Host = "SRV-01",
            Reason = "已知的內部弱點掃描演練"
        });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal(SuppressionTargetTypes.Correlation, dto.TargetType);
        Assert.Equal(CorrelationPatternIds.XdayBruteRdp, dto.CorrelationPatternId);
        Assert.Equal(WebHost.OsWindows, dto.Platform);

        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Correlation,
            CorrelationPatternId = CorrelationPatternIds.LinuxSshBruteSuccess,
            TargetLabel = "SSH 破解得手",
            Scope = SuppressionScopes.Host,
            Host = "SRV-02",
            Reason = "測試"
        });
        var linuxDto = service.GetSuppressions().Single(s => s.CorrelationPatternId == CorrelationPatternIds.LinuxSshBruteSuccess);
        Assert.Equal(WebHost.OsLinux, linuxDto.Platform);
    }

    [Fact]
    public void Correlation目標_不合法的模式Id時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Correlation, CorrelationPatternId = "not-a-real-pattern",
            TargetLabel = "測試", Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "測試"
        }));

        Assert.Contains("關聯模式", ex.Message);
    }

    [Fact]
    public void Volume目標_成功建立_留空標籤時後端自動帶入固定文字()
    {
        var service = Create();

        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Volume, VolumeKind = VolumeKinds.Audit,
            Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "本機常態高稽核量"
        });

        var dto = Assert.Single(service.GetSuppressions());
        Assert.Equal(SuppressionTargetTypes.Volume, dto.TargetType);
        Assert.Equal(VolumeKinds.Audit, dto.VolumeKind);
        Assert.Equal("安全稽核事件量突增", dto.TargetLabel);
    }

    [Fact]
    public void Volume目標_不合法的總量類別時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Volume, VolumeKind = "not-a-real-kind",
            Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "測試"
        }));

        Assert.Contains("總量類別", ex.Message);
    }

    // ── 新三型 Scope 限制：一律僅支援 Host（回饋十六輪批次C-1）────────────────

    [Theory]
    [InlineData(SuppressionTargetTypes.Signature)]
    [InlineData(SuppressionTargetTypes.Correlation)]
    [InlineData(SuppressionTargetTypes.Volume)]
    public void 新三型_Group範圍被拒(string targetType)
    {
        var request = new AddSuppressionRequest { TargetType = targetType, Scope = SuppressionScopes.Group, HostGroupId = 1, Reason = "測試" };
        FillRequiredFields(request, targetType);

        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(request));

        Assert.Contains("僅支援單台主機範圍", ex.Message);
    }

    [Theory]
    [InlineData(SuppressionTargetTypes.Signature)]
    [InlineData(SuppressionTargetTypes.Correlation)]
    [InlineData(SuppressionTargetTypes.Volume)]
    public void 新三型_Site範圍被拒(string targetType)
    {
        var request = new AddSuppressionRequest { TargetType = targetType, Scope = SuppressionScopes.Site, Reason = "測試" };
        FillRequiredFields(request, targetType);

        var ex = Assert.Throws<DomainException>(() => Create().AddSuppression(request));

        Assert.Contains("僅支援單台主機範圍", ex.Message);
    }

    /// <summary>Rule 型不受新三型的 Scope 限制影響——Group／Site 仍走既有的
    /// PreviewSuppression 護欄，維持原行為。</summary>
    [Fact]
    public void Rule目標_不受新三型Scope限制影響_Site與Group仍可建立()
    {
        var service = Create();
        var group = _hostGroups.Upsert(new HostGroup { GroupName = "測試群組" });

        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Site, Reason = "全站" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group.GroupId, Reason = "群組" });

        Assert.Equal(2, service.GetSuppressions().Count);
    }

    private static void FillRequiredFields(AddSuppressionRequest request, string targetType)
    {
        switch (targetType)
        {
            case SuppressionTargetTypes.Signature:
                request.SignatureKey = "a|b|1|1";
                request.TargetLabel = "測試";
                break;
            case SuppressionTargetTypes.Correlation:
                request.CorrelationPatternId = CorrelationPatternIds.StorageChain;
                request.TargetLabel = "測試";
                break;
            case SuppressionTargetTypes.Volume:
                request.VolumeKind = VolumeKinds.Error;
                break;
        }
    }

    [Fact]
    public void 四型各自獨立比對_不因巧合值互相覆寫()
    {
        // Signature 的 SignatureKey 恰好與某條規則的 Id 撞字串也不該互相覆寫——
        // upsert 去重鍵先比 TargetType，兩者分屬不同分區
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Site, Reason = "Rule" });
        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Signature, SignatureKey = BuiltinId, TargetLabel = "撞字串測試",
            Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "Signature"
        });

        Assert.Equal(2, service.GetSuppressions().Count);
    }

    [Fact]
    public void 解除Signature目標抑制_成功()
    {
        var service = Create();
        var key = "System|disk|999|1";
        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Signature, SignatureKey = key, TargetLabel = "測試",
            Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "測試"
        });

        service.RemoveSuppression(SuppressionTargetTypes.Signature, null, key, null, null,
            SuppressionScopes.Host, "SRV-01", null);

        Assert.Empty(service.GetSuppressions());
    }

    [Fact]
    public void 解除Correlation目標抑制_成功()
    {
        var service = Create();
        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Correlation, CorrelationPatternId = CorrelationPatternIds.StorageChain,
            TargetLabel = "測試", Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "測試"
        });

        service.RemoveSuppression(SuppressionTargetTypes.Correlation, null, null, CorrelationPatternIds.StorageChain, null,
            SuppressionScopes.Host, "SRV-01", null);

        Assert.Empty(service.GetSuppressions());
    }

    [Fact]
    public void 引用已移除關聯模式的抑制_清單可載入且標為已退役_可解除()
    {
        _suppressions.SaveAll(new List<RuleSuppression>
        {
            new()
            {
                TargetType = SuppressionTargetTypes.Correlation, CorrelationPatternId = "prtg-storage-evidence-aligned",
                RuleId = "prtg-storage-evidence-aligned", TargetLabel = "舊來源對齊", Scope = SuppressionScopes.Host,
                Host = "SRV-01", Reason = "舊抑制", Platform = WebHost.OsWindows
            },
            new()
            {
                TargetType = SuppressionTargetTypes.Correlation, CorrelationPatternId = CorrelationPatternIds.StorageChain,
                RuleId = CorrelationPatternIds.StorageChain, TargetLabel = "儲存鏈", Scope = SuppressionScopes.Host,
                Host = "SRV-01", Reason = "正常", Platform = WebHost.OsWindows
            }
        });
        var service = Create();

        var list = service.GetSuppressions();
        Assert.Equal(2, list.Count);
        Assert.True(list.Single(s => s.CorrelationPatternId == "prtg-storage-evidence-aligned").Retired);
        Assert.False(list.Single(s => s.CorrelationPatternId == CorrelationPatternIds.StorageChain).Retired);

        service.RemoveSuppression(SuppressionTargetTypes.Correlation, null, null, "prtg-storage-evidence-aligned", null,
            SuppressionScopes.Host, "SRV-01", null);

        var left = Assert.Single(service.GetSuppressions());
        Assert.Equal(CorrelationPatternIds.StorageChain, left.CorrelationPatternId);
    }

    [Fact]
    public void 解除Volume目標抑制_成功()
    {
        var service = Create();
        service.AddSuppression(new AddSuppressionRequest
        {
            TargetType = SuppressionTargetTypes.Volume, VolumeKind = VolumeKinds.Error,
            Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "測試"
        });

        service.RemoveSuppression(SuppressionTargetTypes.Volume, null, null, null, VolumeKinds.Error,
            SuppressionScopes.Host, "SRV-01", null);

        Assert.Empty(service.GetSuppressions());
    }

    // ── 抑制徽章代表筆：最寬範圍優先（回饋十五輪 R3）───────────────────────────

    [Fact]
    public void 規則同時有Host與Site抑制時代表筆取Site不是先建立的Host()
    {
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "先建的 Host" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Site, Reason = "後建的 Site" });

        var rule = service.GetRules().Single(r => r.Id == BuiltinId);

        Assert.Equal(SuppressionScopes.Site, rule.Suppression!.Scope);
        Assert.Equal(2, rule.SuppressionCount);
    }

    [Fact]
    public void 規則同時有Host與Group抑制時代表筆取Group()
    {
        var group = _hostGroups.Upsert(new HostGroup { GroupName = "測試群組" });
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "Host" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group.GroupId, Reason = "Group" });

        var rule = service.GetRules().Single(r => r.Id == BuiltinId);

        Assert.Equal(SuppressionScopes.Group, rule.Suppression!.Scope);
    }

    [Fact]
    public void 只有一筆抑制時SuppressionCount為一且Preview只含這一筆()
    {
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "測試" });

        var rule = service.GetRules().Single(r => r.Id == BuiltinId);

        Assert.Equal(1, rule.SuppressionCount);
        Assert.Single(rule.SuppressionPreview);
    }

    [Fact]
    public void 超過三筆抑制時Preview只取前三筆但SuppressionCount反映全部()
    {
        var group1 = _hostGroups.Upsert(new HostGroup { GroupName = "群組一" });
        var group2 = _hostGroups.Upsert(new HostGroup { GroupName = "群組二" });
        var service = Create();
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Host, Host = "SRV-01", Reason = "1" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Host, Host = "SRV-02", Reason = "2" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group1.GroupId, Reason = "3" });
        service.AddSuppression(BuiltinId, new AddSuppressionRequest { Scope = SuppressionScopes.Group, HostGroupId = group2.GroupId, Reason = "4" });

        var rule = service.GetRules().Single(r => r.Id == BuiltinId);

        Assert.Equal(4, rule.SuppressionCount);
        Assert.Equal(3, rule.SuppressionPreview.Count);
    }

    [Fact]
    public void 沒有抑制時SuppressionCount為零且Preview為空()
    {
        var rule = Create().GetRules().Single(r => r.Id == BuiltinId);

        Assert.Equal(0, rule.SuppressionCount);
        Assert.Empty(rule.SuppressionPreview);
        Assert.Null(rule.Suppression);
    }

    // ── PreviewSuppression：抑制影響面預覽（回饋十四輪 C1）─────────────────────

    [Fact]
    public void PreviewSuppression_Host範圍不適用被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().PreviewSuppression(BuiltinId, SuppressionScopes.Host, null));

        Assert.Contains("Host", ex.Message);
    }

    [Fact]
    public void PreviewSuppression_Group未選群組時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().PreviewSuppression(BuiltinId, SuppressionScopes.Group, null));

        Assert.Contains("主機群組", ex.Message);
    }

    [Fact]
    public void PreviewSuppression_群組不存在時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().PreviewSuppression(BuiltinId, SuppressionScopes.Group, 999));

        Assert.Equal(ApiErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public void PreviewSuppression_規則不存在時被拒()
    {
        var ex = Assert.Throws<DomainException>(() => Create().PreviewSuppression("no-such-rule", SuppressionScopes.Site, null));

        Assert.Equal(ApiErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public void PreviewSuppression_Site範圍只計入啟用中且未合併的主機()
    {
        _hosts.Upsert(new WebHost { HostName = "H1", Active = true });
        _hosts.Upsert(new WebHost { HostName = "H2", Active = true });
        _hosts.Upsert(new WebHost { HostName = "H3", Active = false }); // 停用，不計入

        var preview = Create().PreviewSuppression(BuiltinId, SuppressionScopes.Site, null);

        Assert.Equal(2, preview.AffectedHostCount);
        Assert.Equal(14, preview.WindowDays);
        Assert.False(preview.ApproximateForLinux);
    }

    [Fact]
    public void PreviewSuppression_Group範圍只統計該群組成員的主機Id()
    {
        var target = _hostGroups.Upsert(new HostGroup { GroupName = "DB 伺服器" });
        var other = _hostGroups.Upsert(new HostGroup { GroupName = "Web 伺服器" });
        var db1 = _hosts.Upsert(new WebHost { HostName = "DB1", Active = true, GroupIds = new List<long> { target.GroupId } });
        var db2 = _hosts.Upsert(new WebHost { HostName = "DB2", Active = true, GroupIds = new List<long> { target.GroupId } });
        _hosts.Upsert(new WebHost { HostName = "WEB1", Active = true, GroupIds = new List<long> { other.GroupId } });

        var preview = Create().PreviewSuppression(BuiltinId, SuppressionScopes.Group, target.GroupId);

        Assert.Equal(2, preview.AffectedHostCount);
        Assert.NotNull(_issueAggregateQuery.LastCall);
        var requestedHostIds = _issueAggregateQuery.LastCall!.Value.HostIds!.OrderBy(x => x).ToList();
        Assert.Equal(new[] { db1.HostId, db2.HostId }.OrderBy(x => x), requestedHostIds);
    }

    /// <summary>
    /// M 值精準對應 KnownIssueCatalog.FindRule 同一套比對邏輯（來源子字串＋EventId 精確符合）：
    /// Source 含子字串但 EventId 不符、或 Source 不含子字串的聚合列都不該被算進命中次數。
    /// </summary>
    [Fact]
    public void PreviewSuppression_Windows規則精準比對SourcePattern子字串與EventId()
    {
        _hosts.Upsert(new WebHost { HostName = "H1", Active = true }); // Site 範圍至少要有一台存活主機，查詢才不會被空集合短路
        _issueAggregateQuery.Result = new List<IssueAggregate>
        {
            new() { Source = "disk", EventId = 153, TotalCount = 42 },        // 精準命中
            new() { Source = "disk-controller", EventId = 153, TotalCount = 3 }, // Source 含子字串，命中
            new() { Source = "disk", EventId = 999, TotalCount = 100 },       // EventId 不符，不計入
            new() { Source = "network", EventId = 153, TotalCount = 50 }      // Source 不符，不計入
        };

        var preview = Create().PreviewSuppression(BuiltinId, SuppressionScopes.Site, null);

        Assert.Equal(45, preview.RecentHitCount);
    }

    /// <summary>
    /// Linux 規則沒有 EventKey 可用（lf_top_issues 沒存），只能以 ProgramPattern 對 Source
    /// 做子字串比對——涵蓋面因此寬於這條規則實際命中的次數，ApproximateForLinux 必須誠實標記。
    /// </summary>
    [Fact]
    public void PreviewSuppression_Linux規則以ProgramPattern子字串比對且標記為近似值()
    {
        var linuxRule = new KnownIssueRule
        {
            Id = "builtin-linux-ssh-bruteforce",
            Origin = "builtin",
            Enabled = true,
            Platform = "linux",
            ProgramPattern = "sshd",
            Category = IssueCategory.Security,
            Severity = IssueSeverity.High,
            Description = "SSH 暴力破解嘗試",
            CountThreshold = 10
        };
        _rules.Content.Rules.Add(linuxRule);
        _hosts.Upsert(new WebHost { HostName = "H1", Active = true }); // Site 範圍至少要有一台存活主機，查詢才不會被空集合短路
        _issueAggregateQuery.Result = new List<IssueAggregate>
        {
            new() { Source = "sshd", EventId = 0, TotalCount = 30 },   // 同 program 的另一條規則（如 ssh-accept）也會被算進來
            new() { Source = "httpd", EventId = 0, TotalCount = 99 }   // 不同 program，不計入
        };

        var preview = Create().PreviewSuppression(linuxRule.Id, SuppressionScopes.Site, null);

        Assert.Equal(30, preview.RecentHitCount);
        Assert.True(preview.ApproximateForLinux);
    }

    // ── PreviewSuppression：PRTG 規則分路（task-46-A3）─────────────────────────────

    private static KnownIssueRule PrtgDownRule() =>
        KnownIssueSeed.CreateRules().Single(r => r.Id == "builtin-prtg-down");

    private static LogIssueSignature PrtgTopIssue(string eventKey) => new()
    {
        LogName = "PRTG",
        Source = eventKey.StartsWith("prtg:flapping", StringComparison.Ordinal) ? "PRTG:flapping" : "PRTG:down",
        EventId = 0,
        EntryType = LogForesight.Core.Models.LogEntryType.Warning,
        EventKey = eventKey,
        Category = IssueCategory.Other,
        Severity = IssueSeverity.High,
        Count = 1
    };

    /// <summary>
    /// PRTG 規則沒有 SourcePattern：過去落進 Windows 分支以空字串比對、命中數恆為 0。
    /// 改依 EventKey 的 prtg:{代碼}: 前綴計數，且只算目標主機集合上的列（真 SQLite 驗 SQL 端主機篩選）。
    /// </summary>
    [Fact]
    public void PreviewSuppression_PRTG規則依EventKey前綴計數且只算目標主機()
    {
        using var fx = new EfSqliteFixture();
        var records = new EfAnalysisRecordStore(fx.NewContext, "test");
        var query = new EfIssueAggregateQuery(fx.NewContext, _hosts);

        var rule = PrtgDownRule();
        _rules.Content.Rules.Add(rule);

        var group = _hostGroups.Upsert(new HostGroup { GroupName = "PRTG 群組" });
        var h1 = _hosts.Upsert(new WebHost { HostName = "P1", Active = true, GroupIds = new List<long> { group.GroupId } });
        var h2 = _hosts.Upsert(new WebHost { HostName = "P2", Active = true, GroupIds = new List<long> { group.GroupId } });
        var h3 = _hosts.Upsert(new WebHost { HostName = "P3", Active = true });

        var day = DateTime.Today.AddDays(-1);
        records.Append(new DailyAnalysisRecord
        {
            HostId = h1.HostId, Host = "P1", Date = day, RiskLevel = RiskLevels.Low,
            TopIssues = new List<LogIssueSignature> { PrtgTopIssue("prtg:down:1"), PrtgTopIssue("prtg:flapping:9") }
        });
        records.Append(new DailyAnalysisRecord
        {
            HostId = h2.HostId, Host = "P2", Date = day, RiskLevel = RiskLevels.Low,
            TopIssues = new List<LogIssueSignature> { PrtgTopIssue("prtg:down:2") }
        });
        records.Append(new DailyAnalysisRecord
        {
            HostId = h3.HostId, Host = "P3", Date = day, RiskLevel = RiskLevels.Low,
            TopIssues = new List<LogIssueSignature> { PrtgTopIssue("prtg:down:3") }
        });

        var service = new RuleAdminService(_rules, _seeds, _suppressions, _users,
            FakeCurrentUser.WithCapabilities(Capability.Maintain), _audit, _hostGroups, _hosts, query);

        var site = service.PreviewSuppression(rule.Id, SuppressionScopes.Site, null);
        var grouped = service.PreviewSuppression(rule.Id, SuppressionScopes.Group, group.GroupId);

        Assert.Equal(3, site.RecentHitCount);      // flapping:9 不算進 down
        Assert.Equal(2, grouped.RecentHitCount);   // P3 不在群組內
        Assert.False(site.ApproximateForLinux);
        Assert.True(site.ApproximateForPrtg);
    }

    // ── MatchOrder：比對順序可見化（回饋十五輪 B-1）─────────────────────────────

    private static KnownIssueRule LinuxRuleFixture(string id, bool enabled = true) => new()
    {
        Id = id, Origin = "custom", Enabled = enabled, Platform = "linux", ProgramPattern = "sshd",
        Category = IssueCategory.Security, Severity = IssueSeverity.High, Description = "測試", CountThreshold = 1
    };

    [Fact]
    public void MatchOrder反映清單順序_同平台規則依序編號從一開始()
    {
        // 建構子已放入 BuiltinId（清單第一條）；再手動 append 兩條，模擬 FindRule 的實際比對序位
        _rules.Content.Rules.Add(new KnownIssueRule
        {
            Id = "custom-second", Origin = "custom", Enabled = true, Platform = "windows",
            SourcePattern = "app2", EventIds = new[] { 1 }, Category = IssueCategory.Service,
            Severity = IssueSeverity.Medium, Description = "測試", CountThreshold = 1
        });
        _rules.Content.Rules.Add(new KnownIssueRule
        {
            Id = "custom-third", Origin = "custom", Enabled = true, Platform = "windows",
            SourcePattern = "app3", EventIds = new[] { 1 }, Category = IssueCategory.Service,
            Severity = IssueSeverity.Medium, Description = "測試", CountThreshold = 1
        });

        var rules = Create().GetRules();

        Assert.Equal(1, rules.Single(r => r.Id == BuiltinId).MatchOrder);
        Assert.Equal(2, rules.Single(r => r.Id == "custom-second").MatchOrder);
        Assert.Equal(3, rules.Single(r => r.Id == "custom-third").MatchOrder);
    }

    /// <summary>FindRule／FindLinuxRule 是兩套獨立比對邏輯——Windows 規則中間插一條 Linux 規則，
    /// 不該打斷 Windows 側的順位編號，Linux 規則也從自己的 1 開始算，不看物理清單位置。</summary>
    [Fact]
    public void MatchOrder_Windows與Linux分開計數_不受清單中彼此交錯影響()
    {
        // 清單物理順序：[BuiltinId(win), linux-a, custom-second(win), linux-b]——刻意交錯
        _rules.Content.Rules.Add(LinuxRuleFixture("linux-a"));
        _rules.Content.Rules.Add(new KnownIssueRule
        {
            Id = "custom-second", Origin = "custom", Enabled = true, Platform = "windows",
            SourcePattern = "app2", EventIds = new[] { 1 }, Category = IssueCategory.Service,
            Severity = IssueSeverity.Medium, Description = "測試", CountThreshold = 1
        });
        _rules.Content.Rules.Add(LinuxRuleFixture("linux-b"));

        var rules = Create().GetRules();

        Assert.Equal(1, rules.Single(r => r.Id == BuiltinId).MatchOrder);
        Assert.Equal(2, rules.Single(r => r.Id == "custom-second").MatchOrder);
        Assert.Equal(1, rules.Single(r => r.Id == "linux-a").MatchOrder);
        Assert.Equal(2, rules.Single(r => r.Id == "linux-b").MatchOrder);
    }

    /// <summary>停用規則依然佔一個順位——順序是清單事實，不是「目前有效比對序位」，
    /// 停用只是不參與比對，列上仍照實顯示（同 RuleValidator 的遮蔽偵測語意）。</summary>
    [Fact]
    public void MatchOrder_停用規則仍計入順序不被跳過()
    {
        _rules.Content.Rules.Add(new KnownIssueRule
        {
            Id = "custom-disabled", Origin = "custom", Enabled = false, Platform = "windows",
            SourcePattern = "app2", EventIds = new[] { 1 }, Category = IssueCategory.Service,
            Severity = IssueSeverity.Medium, Description = "測試", CountThreshold = 1
        });
        _rules.Content.Rules.Add(new KnownIssueRule
        {
            Id = "custom-third", Origin = "custom", Enabled = true, Platform = "windows",
            SourcePattern = "app3", EventIds = new[] { 1 }, Category = IssueCategory.Service,
            Severity = IssueSeverity.Medium, Description = "測試", CountThreshold = 1
        });

        var rules = Create().GetRules();

        Assert.Equal(2, rules.Single(r => r.Id == "custom-disabled").MatchOrder);
        Assert.Equal(3, rules.Single(r => r.Id == "custom-third").MatchOrder);
    }

    // ── PRTG 適用分類 ────────────────────────────────────────────────

    private static SaveRuleRequest PrtgRequest(string id, string? sensorCategory) => new()
    {
        Id = id,
        Enabled = true,
        Platform = "prtg",
        PrtgRuleCode = "down",
        PrtgThreshold = 45,
        PrtgSensorCategory = sensorCategory,
        Category = "Hardware",
        Severity = "High",
        Description = "硬體 sensor Down",
        CountThreshold = 1,
        PlainExplanation = "硬體故障",
        Impact = "主機可能停機",
        LikelyCauses = new List<string> { "風扇故障" },
        NextSteps = new List<string> { "檢查硬體" }
    };

    [Fact]
    public void PRTG規則_建立帶分類後讀回分類一致且去空白()
    {
        var service = Create();

        var dto = service.SaveRule(PrtgRequest("custom-prtg-hw", "  hardware "));

        Assert.Equal("hardware", dto.PrtgSensorCategory);
        var stored = _rules.Content.Rules.Single(r => r.Id == "custom-prtg-hw");
        Assert.Equal("hardware", stored.PrtgSensorCategory);
        Assert.Equal("hardware", service.GetRules().Single(r => r.Id == "custom-prtg-hw").PrtgSensorCategory);
    }

    [Fact]
    public void PRTG規則_分類空白視為不限分類_非PRTG規則一律存null()
    {
        var service = Create();

        service.SaveRule(PrtgRequest("custom-prtg-any", "   "));
        var windows = ValidRequest("custom-win");
        windows.PrtgSensorCategory = "hardware";
        service.SaveRule(windows);

        Assert.Null(_rules.Content.Rules.Single(r => r.Id == "custom-prtg-any").PrtgSensorCategory);
        Assert.Null(_rules.Content.Rules.Single(r => r.Id == "custom-win").PrtgSensorCategory);
    }

    [Fact]
    public void PRTG規則_不合法分類拒絕儲存()
    {
        var ex = Assert.Throws<DomainException>(() => Create().SaveRule(PrtgRequest("custom-prtg-bad", "bogus")));

        Assert.Contains("PrtgSensorCategory", ex.Message);
    }

    [Fact]
    public void 回復預設_預覽差異含PRTG適用分類()
    {
        var seedRule = new KnownIssueRule
        {
            Id = "builtin-prtg-down-hardware", Origin = "builtin", Enabled = true, Scope = "all", Platform = "prtg",
            PrtgRuleCode = "down", PrtgThreshold = 45, PrtgSensorCategory = "hardware",
            Category = IssueCategory.Hardware, Severity = IssueSeverity.High, Description = "硬體 sensor Down",
            CountThreshold = 1, PlainExplanation = "硬體故障", Impact = "主機可能停機",
            LikelyCauses = new[] { "風扇故障" }, NextSteps = new[] { "檢查硬體" }
        };
        _rules.Content.Rules.Add(seedRule);
        _seeds.Sync(_rules.Content.Rules.ToList(), seedVersion: 1);
        var service = Create();
        var prtgRequest = PrtgRequest("builtin-prtg-down-hardware", "availability");
        prtgRequest.Version = VersionOf(service, "builtin-prtg-down-hardware");
        service.SaveRule(prtgRequest);

        var preview = service.PreviewRestore("builtin-prtg-down-hardware");

        var diff = Assert.Single(preview.Differences, d => d.Field == "PRTG 適用分類");
        Assert.Equal("availability", diff.Current);
        Assert.Equal("hardware", diff.Seed);
    }

    [Fact]
    public void 沒有就緒sensor時記憶體使用趨勢規則啟用被拒()
    {
        var rule = new KnownIssueRule
        {
            Id = "builtin-memory-used-trend", Origin = "builtin", Enabled = false, Platform = "prtg",
            PrtgRuleCode = PrtgRuleEvaluator.RuleMemoryUsedTrend, PrtgSensorCategory = PrtgSensorCategories.Memory,
            PrtgTrendThresholds = PrtgTrendThresholds.MemoryProvisional,
            Category = IssueCategory.Resource, Severity = IssueSeverity.Medium,
            Description = "memory trend", CountThreshold = 1
        };
        _rules.Content.Rules.Add(rule);
        var controller = new RulesController(Create());

        var ex = Assert.Throws<DomainException>(() => controller.SetEnabled(rule.Id,
            new SetRuleEnabledRequest { Enabled = true }));

        Assert.Contains("無法啟用", ex.Message);
        Assert.Contains("PRTG 維護", ex.Message);
        Assert.False(_rules.Content.Rules.Single(r => r.Id == rule.Id).Enabled);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 沒有就緒sensor時CPU負載趨勢規則啟用被拒()
    {
        var rule = new KnownIssueRule
        {
            Id = "builtin-cpu-load-trend", Origin = "builtin", Enabled = false, Platform = "prtg",
            PrtgRuleCode = PrtgRuleEvaluator.RuleCpuLoadTrend, PrtgSensorCategory = PrtgSensorCategories.Cpu,
            PrtgTrendThresholds = PrtgTrendThresholds.CpuProvisional,
            Category = IssueCategory.Resource, Severity = IssueSeverity.Medium,
            Description = "cpu trend", CountThreshold = 1
        };
        _rules.Content.Rules.Add(rule);
        var controller = new RulesController(Create());

        var ex = Assert.Throws<DomainException>(() => controller.SetEnabled(rule.Id,
            new SetRuleEnabledRequest { Enabled = true }));

        Assert.Contains("無法啟用", ex.Message);
        Assert.Contains("PRTG 維護", ex.Message);
        Assert.False(_rules.Content.Rules.Single(r => r.Id == rule.Id).Enabled);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 沒有就緒sensor時Ping延遲趨勢規則啟用被拒()
    {
        var rule = new KnownIssueRule
        {
            Id = "builtin-ping-latency-trend", Origin = "builtin", Enabled = false, Platform = "prtg",
            PrtgRuleCode = PrtgRuleEvaluator.RulePingLatencyTrend, PrtgSensorCategory = PrtgSensorCategories.Availability,
            PrtgTrendThresholds = PrtgTrendThresholds.PingProvisional,
            Category = IssueCategory.Service, Severity = IssueSeverity.Medium,
            Description = "ping trend", CountThreshold = 1
        };
        _rules.Content.Rules.Add(rule);
        var controller = new RulesController(Create());

        var ex = Assert.Throws<DomainException>(() => controller.SetEnabled(rule.Id,
            new SetRuleEnabledRequest { Enabled = true }));

        Assert.Contains("無法啟用", ex.Message);
        Assert.Contains("PRTG 維護", ex.Message);
        Assert.False(_rules.Content.Rules.Single(r => r.Id == rule.Id).Enabled);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 記憶體趨勢規則有28個完整日就緒sensor時啟用成功()
    {
        using var fx = new EfSqliteFixture();
        var yesterday = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        const long deviceId = 3201, sensorId = 4201;
        using (var db = fx.NewContext())
        {
            db.PrtgDevices.Add(new PrtgDeviceRow { Objid = deviceId });
            db.PrtgSensors.Add(new PrtgSensorRow
            {
                Objid = sensorId,
                DeviceObjid = deviceId,
                Category = PrtgSensorCategories.Memory,
                SensorType = "SNMP Memory",
                Name = "Memory Total"
            });
            for (var offset = -35; offset <= 0; offset++)
            {
                var date = yesterday.ToDateTime(TimeOnly.MinValue).AddDays(offset);
                db.PrtgHostMaps.Add(new PrtgHostMapRow
                {
                    DeviceObjid = deviceId,
                    MapDate = date.Date,
                    HostId = 1,
                    MapStatus = PrtgMapStatus.Ok
                });
            }
            db.SaveChanges();
        }

        var prtgStore = new EfPrtgStore(fx.NewContext);
        var rows = new List<PrtgValueRow>();
        for (var offset = -27; offset <= 0; offset++)
        {
            var day = yesterday.ToDateTime(TimeOnly.MinValue).AddDays(offset);
            for (var hour = 0; hour < PrtgValueAssessment.MinDailyUsableHours; hour++)
            {
                rows.Add(new PrtgValueRow
                {
                    SensorObjid = sensorId,
                    PeriodStart = day.AddHours(hour),
                    AvgValue = 25.0 + (offset + 30) * 0.1,
                    Quality = PrtgDataQuality.Ok,
                    CreatedAt = DateTime.UtcNow
                });
            }
        }
        prtgStore.UpsertValues(rows);

        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostId = 1, HostName = "active-host", Active = true });
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.RetentionDays = 730; s.PrtgRetentionDays = 730; });
        var memoryRule = new KnownIssueRule
        {
            Id = "builtin-memory-used-trend",
            Origin = "builtin",
            Enabled = false,
            Platform = "prtg",
            PrtgRuleCode = PrtgRuleEvaluator.RuleMemoryUsedTrend,
            PrtgSensorCategory = PrtgSensorCategories.Memory,
            PrtgTrendThresholds = PrtgTrendThresholds.MemoryProvisional,
            Category = IssueCategory.Resource,
            Severity = IssueSeverity.Medium,
            Description = "memory trend",
            CountThreshold = 1,
            PlainExplanation = "記憶體持續上升",
            Impact = "可能 OOM",
            LikelyCauses = new[] { "記憶體洩漏" },
            NextSteps = new[] { "檢查程式" }
        };
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = 1, Rules = new List<KnownIssueRule> { memoryRule } } };
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var audit = new RecordingAuditService();
        var service = new RuleAdminService(ruleStore, new FakeRuleSeedStore(), new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), audit, new FakeHostGroupStore(),
            hosts, new FakeIssueAggregateQuery(), assessment, settings,
            new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));

        service.SetEnabled(memoryRule.Id, true);

        Assert.True(ruleStore.Content.Rules.Single(r => r.Id == memoryRule.Id).Enabled);
        Assert.Single(audit.Entries, e => e.Action == AuditActions.RuleEnable);
    }

    [Fact]
    public void 記憶體趨勢規則只有27個完整日時啟用被拒_守門走真實評估()
    {
        using var fx = new EfSqliteFixture();
        var yesterday = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        const long deviceId = 3201, sensorId = 4201;
        using (var db = fx.NewContext())
        {
            db.PrtgDevices.Add(new PrtgDeviceRow { Objid = deviceId });
            db.PrtgSensors.Add(new PrtgSensorRow
            {
                Objid = sensorId,
                DeviceObjid = deviceId,
                Category = PrtgSensorCategories.Memory,
                SensorType = "SNMP Memory",
                Name = "Memory Total"
            });
            for (var offset = -35; offset <= 0; offset++)
            {
                var date = yesterday.ToDateTime(TimeOnly.MinValue).AddDays(offset);
                db.PrtgHostMaps.Add(new PrtgHostMapRow
                {
                    DeviceObjid = deviceId,
                    MapDate = date.Date,
                    HostId = 1,
                    MapStatus = PrtgMapStatus.Ok
                });
            }
            db.SaveChanges();
        }

        var prtgStore = new EfPrtgStore(fx.NewContext);
        var rows = new List<PrtgValueRow>();
        for (var offset = -26; offset <= 0; offset++)
        {
            var day = yesterday.ToDateTime(TimeOnly.MinValue).AddDays(offset);
            for (var hour = 0; hour < PrtgValueAssessment.MinDailyUsableHours; hour++)
            {
                rows.Add(new PrtgValueRow
                {
                    SensorObjid = sensorId,
                    PeriodStart = day.AddHours(hour),
                    AvgValue = 25.0 + (offset + 30) * 0.1,
                    Quality = PrtgDataQuality.Ok,
                    CreatedAt = DateTime.UtcNow
                });
            }
        }
        prtgStore.UpsertValues(rows);

        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostId = 1, HostName = "active-host", Active = true });
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.RetentionDays = 730; s.PrtgRetentionDays = 730; });
        var memoryRule = new KnownIssueRule
        {
            Id = "builtin-memory-used-trend",
            Origin = "builtin",
            Enabled = false,
            Platform = "prtg",
            PrtgRuleCode = PrtgRuleEvaluator.RuleMemoryUsedTrend,
            PrtgSensorCategory = PrtgSensorCategories.Memory,
            PrtgTrendThresholds = PrtgTrendThresholds.MemoryProvisional,
            Category = IssueCategory.Resource,
            Severity = IssueSeverity.Medium,
            Description = "memory trend",
            CountThreshold = 1,
            PlainExplanation = "記憶體持續上升",
            Impact = "可能 OOM",
            LikelyCauses = new[] { "記憶體洩漏" },
            NextSteps = new[] { "檢查程式" }
        };
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = 1, Rules = new List<KnownIssueRule> { memoryRule } } };
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var audit = new RecordingAuditService();
        var service = new RuleAdminService(ruleStore, new FakeRuleSeedStore(), new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), audit, new FakeHostGroupStore(),
            hosts, new FakeIssueAggregateQuery(), assessment, settings,
            new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));

        var ex = Assert.Throws<DomainException>(() => service.SetEnabled(memoryRule.Id, true));

        Assert.Contains("無法啟用", ex.Message);
        Assert.False(ruleStore.Content.Rules.Single(r => r.Id == memoryRule.Id).Enabled);
        Assert.Empty(audit.Entries);
    }

    [Fact]
    public void 趨勢規則門檻無效時儲存被拒()
    {
        var service = Create();
        var request = new SaveRuleRequest
        {
            Id = "custom-memory-trend",
            Enabled = false,
            Platform = "prtg",
            PrtgRuleCode = PrtgRuleEvaluator.RuleMemoryUsedTrend,
            PrtgSensorCategory = PrtgSensorCategories.Memory,
            PrtgTrendThresholds = new PrtgTrendThresholds(
                WindowDays: 20,
                MinimumValidDays: 28,
                MinimumSlopePerDay: 0.3,
                MinimumWorseningDayRatio: 0.70,
                TargetValue: 90,
                HorizonDays: 7,
                RecentDays: 7,
                BaselineMultiplier: 1),
            Category = "Resource",
            Severity = "Medium",
            Description = "memory trend invalid",
            CountThreshold = 1,
            PlainExplanation = "測試說明",
            Impact = "測試影響",
            LikelyCauses = new() { "測試原因" },
            NextSteps = new() { "測試步驟" }
        };

        var ex = Assert.Throws<DomainException>(() => service.SaveRule(request));
        Assert.Contains("趨勢規則門檻無效", ex.Message);
    }

    [Fact]
    public void 試算記憶體趨勢草稿回傳CurrentValue與百分比單位()
    {
        using var fx = new EfSqliteFixture();
        var previewDay = new DateOnly(2026, 9, 30);
        const long deviceId = 3301, sensorId = 4301;
        using (var db = fx.NewContext())
        {
            db.PrtgDevices.Add(new PrtgDeviceRow { Objid = deviceId });
            db.PrtgSensors.Add(new PrtgSensorRow
            {
                Objid = sensorId,
                DeviceObjid = deviceId,
                Category = PrtgSensorCategories.Memory,
                SensorType = "SNMP Memory",
                Name = "Memory Total"
            });
            for (var offset = -35; offset <= 0; offset++)
            {
                var date = previewDay.ToDateTime(TimeOnly.MinValue).AddDays(offset);
                db.PrtgHostMaps.Add(new PrtgHostMapRow
                {
                    DeviceObjid = deviceId,
                    MapDate = date.Date,
                    HostId = 1,
                    MapStatus = PrtgMapStatus.Ok
                });
            }
            db.SaveChanges();
        }

        var prtgStore = new EfPrtgStore(fx.NewContext);
        var rows = new List<PrtgValueRow>();
        for (var offset = -27; offset <= 0; offset++)
        {
            var day = previewDay.ToDateTime(TimeOnly.MinValue).AddDays(offset);
            for (var hour = 0; hour < PrtgValueAssessment.MinDailyUsableHours; hour++)
            {
                rows.Add(new PrtgValueRow
                {
                    SensorObjid = sensorId,
                    PeriodStart = day.AddHours(hour),
                    AvgValue = 30.0 + offset * 0.1, // 30% free -> 70% used on latest day (offset 0)
                    Quality = PrtgDataQuality.Ok,
                    CreatedAt = DateTime.UtcNow
                });
            }
        }
        prtgStore.UpsertValues(rows);

        var hosts = new FakeHostStore();
        hosts.Upsert(new WebHost { HostId = 1, HostName = "active-host", Active = true });
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.RetentionDays = 730; s.PrtgRetentionDays = 730; });
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { SeedVersion = KnownIssueSeed.Version, Rules = KnownIssueSeed.CreateRules() } };
        var assessment = new PrtgValueAssessment(new EfPrtgStore(fx.NewContext), new Dictionary<string, PrtgValueSemantic>());
        var service = new RuleAdminService(ruleStore, new FakeRuleSeedStore(), new FakeSuppressionStore(), new FakeUserStore(),
            FakeCurrentUser.WithCapabilities(Capability.Maintain), new RecordingAuditService(), new FakeHostGroupStore(),
            hosts, new FakeIssueAggregateQuery(), assessment, settings,
            new FixedVisibilityService(hosts.GetAll().Select(h => h.HostId)));

        var request = new DiskTrendRulePreviewRequest
        {
            FromDate = previewDay,
            ThroughDate = previewDay,
            Rule = new SaveRuleRequest
            {
                Id = "custom-memory-preview",
                Enabled = false,
                Platform = "prtg",
                PrtgRuleCode = PrtgRuleEvaluator.RuleMemoryUsedTrend,
                PrtgSensorCategory = PrtgSensorCategories.Memory,
                PrtgTrendThresholds = PrtgTrendThresholds.MemoryProvisional,
                Category = "Resource",
                Severity = "Medium",
                Description = "preview memory",
                CountThreshold = 1,
                PlainExplanation = "記憶體草稿試算",
                Impact = "草稿試算",
                LikelyCauses = new() { "草稿試算" },
                NextSteps = new() { "草稿試算" }
            }
        };

        var preview = service.PreviewDiskTrend(request);
        var row = Assert.Single(preview.Rows);
        Assert.True(row.DataReady);
        Assert.True(row.SemanticReady);
        Assert.True(row.Applicable);
        Assert.True(row.Eligible);
        Assert.Equal(70.0, row.CurrentValue);
        Assert.Equal("%", row.ValueUnit);
    }
}

// ── 測試替身 ─────────────────────────────────────────────────────────────────
// FakeRuleStore／FakeRuleSeedStore／FakeSuppressionStore 已搬到 TestDoubles\RuleAdminFakes.cs
// （FakeRuleStore 已被其他測試檔共用）。
