using LogForesight.Core.Configuration;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

public sealed class ScheduleRunPreviewNetiqAttemptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LogForesight-preview-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;

    public ScheduleRunPreviewNetiqAttemptTests()
    {
        Directory.CreateDirectory(_root);
        _backend = new StorageBackend(new StorageSettings
        {
            Type = "Sqlite",
            ConnectionString = $"Data Source={Path.Combine(_root, "preview.db")};Pooling=False"
        }, _root);
    }

    [Fact]
    public void Missing_only_preview_includes_hosts_with_failed_receipts_and_excludes_successful_receipts()
    {
        SeedParentRows(new long[] { 1, 2, 3, 4, 5 }, DateTime.Today.AddDays(-1));
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 1, 2, 3, 4 }, DateTime.Today.AddDays(-1), 10, "failed");
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 5 }, DateTime.Today.AddDays(-1), 10, "success");

        var response = Controller(new[] { 1L, 2, 3, 4, 5 }).RunPreview("all", null, null, onlyMissingOrFailed: true, backfillDays: 1);

        Assert.True(response.Success);
        Assert.Equal(4, response.Data!.HostCount);
    }

    [Fact]
    public void Missing_only_preview_counts_empty_once_receipts()
    {
        var day = DateTime.Today.AddDays(-1);
        SeedParentRows(new long[] { 1, 2 }, day);
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 1 }, day, 12, NetiqAttemptStatus.EmptyOnce);
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 2 }, day, 12, NetiqAttemptStatus.Success);

        var response = Controller(new long[] { 1, 2 }).RunPreview("all", null, null, onlyMissingOrFailed: true, backfillDays: 1);

        Assert.Equal(1, response.Data!.HostCount);
    }

    [Fact]
    public void Missing_only_preview_counts_all_pipeline_failure_receipt_states()
    {
        var day = DateTime.Today.AddDays(-1);
        SeedParentRows(new long[] { 1, 2, 3, 4, 5, 6 }, day);
        var statuses = new[] { "failed", "running", "partial", "retained-incomplete", "stopped" };
        for (var i = 0; i < statuses.Length; i++)
            NetiqSourceAttempt.RecordBatch(_backend, new[] { (long)i + 1 }, day, 11, statuses[i]);
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 6 }, day, 11, "success");

        var response = Controller(new long[] { 1, 2, 3, 4, 5, 6 }).RunPreview("all", null, null, onlyMissingOrFailed: true, backfillDays: 1);

        Assert.True(response.Success);
        Assert.Equal(5, response.Data!.HostCount);
    }

    [Fact]
    public void Missing_only_preview_counts_local_missing_host_and_failed_Netiq_but_not_successful_Netiq()
    {
        var day = DateTime.Today.AddDays(-1);
        SeedParentRows(new long[] { 1, 2 }, day);
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 1 }, day, 12, "failed");
        NetiqSourceAttempt.RecordBatch(_backend, new long[] { 2 }, day, 12, "success");

        var response = Controller(new long[] { 1, 2 }).RunPreview("all", null, null, onlyMissingOrFailed: true, backfillDays: 1);

        Assert.True(response.Success);
        Assert.Equal(1, response.Data!.HostCount);
    }

    [Fact]
    public void Missing_only_preview_returns_explicit_error_for_malformed_receipt()
    {
        var day = DateTime.Today.AddDays(-1);
        SeedParentRows(new long[] { 1 }, day);
        using (var db = _backend.CreateContext())
        {
            db.LogLines.Add(new LogLineRow
            {
                LogKey = NetiqSourceAttempt.LogKey(day, 1),
                Line = "{malformed",
                CreatedAt = DateTime.Now
            });
            db.SaveChanges();
        }

        var ex = Assert.Throws<DomainException>(() =>
            Controller(new long[] { 1 }).RunPreview("all", null, null, onlyMissingOrFailed: true, backfillDays: 1));

        Assert.Equal("netiq_attempt_ledger_invalid", ex.Code);
        Assert.Contains("無法準確預覽", ex.Message);
    }

    /// <summary>B3：網段輸入格式錯誤是專屬例外，回 NormalizeSubnetPrefix 寫好的原訊息</summary>
    [Fact]
    public void 網段格式錯誤_回專屬例外的原訊息()
    {
        var original = Assert.Throws<SubnetPrefixFormatException>(() => SentinelQueryBuilder.NormalizeSubnetPrefix("10")).Message;
        var hosts = new HostStore(_backend.Blob("hosts"));

        var ex = Assert.Throws<DomainException>(() =>
            ScheduleController.ResolveSegmentHostIds("10", hosts, new SentinelStore(_backend.Blob("sentinels"))));

        Assert.Equal(original, ex.Message);
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
    }

    /// <summary>B3：回執帳本讀取擲框架例外（不是 InvalidDataException）時，不被當成「帳本損毀」的領域訊息，也不外洩原文</summary>
    [Fact]
    public void 回執帳本讀取擲框架例外_回固定說明而不是帳本損毀訊息()
    {
        var day = DateTime.Today.AddDays(-1);
        SeedParentRows(new long[] { 1 }, day);
        using (var db = _backend.CreateContext())
            db.Database.ExecuteSqlRaw("DROP TABLE lf_log_lines;");

        var ex = Assert.ThrowsAny<Exception>(() =>
            Controller(new long[] { 1 }).RunPreview("all", null, null, onlyMissingOrFailed: true, backfillDays: 1));

        Assert.IsNotType<DomainException>(ex);
        var (status, code, message) = LogForesight.Web.Filters.ApiExceptionMapping.Map(ex, new Microsoft.AspNetCore.Http.DefaultHttpContext());
        Assert.Equal(500, status);
        Assert.NotEqual("netiq_attempt_ledger_invalid", code);
        Assert.DoesNotContain("lf_log_lines", message);
        Assert.DoesNotContain("no such table", message, StringComparison.OrdinalIgnoreCase);
    }

    private void SeedParentRows(IEnumerable<long> ids, DateTime date)
    {
        var store = _backend.RecordStore();
        store.Append(new DailyAnalysisRecord
        {
            Date = date,
            HostId = 0,
            Host = Environment.MachineName,
            RiskLevel = "低",
            AiAnalyzed = false,
            AiPending = false
        });
        foreach (var id in ids)
        {
            store.Append(new DailyAnalysisRecord
            {
                Date = date,
                HostId = id,
                Host = "preview-host-" + id,
                LogSource = AnalysisLogSource.Netiq,
                RiskLevel = "低",
                AiAnalyzed = false,
                AiPending = false
            });
        }
    }

    [Fact]
    public void 站台主機已停用_全部範圍不含本機_指定它時擋下()
    {
        var site = new WebHost { HostId = 90, HostName = Environment.MachineName, Source = "local", Active = false };

        var preview = Controller(new long[] { 1 }, site).RunPreview("all", null, null, onlyMissingOrFailed: false, backfillDays: 1);
        Assert.Equal(1, preview.Data!.HostCount); // 只有那 1 台 NetIQ，不含停用的本機

        // FakeHostStore 新增時自行配發 HostId，要等 Controller 建好（Upsert 之後）才讀得到實際的 id
        var controller = Controller(new long[] { 1 }, site);
        var siteId = controller.RunPreview("all", null, null, onlyMissingOrFailed: false, backfillDays: 1).Data!.HostCount > 0
            ? _lastHosts!.GetAll().Single(h => h.HostName == Environment.MachineName).HostId
            : 0;
        var ex = Assert.Throws<DomainException>(() =>
            controller.RunPreview("host", null, siteId, onlyMissingOrFailed: false, backfillDays: 1));
        Assert.Contains("停用", ex.Message);
    }

    [Theory]
    [InlineData("netiq", 1, null, null)]        // 只有 NetIQ：天數留空用維護頁的回望天數
    [InlineData("local", null, 14, null)]       // 只有本機：天數留空用趨勢窗口
    [InlineData("both", 1, 14, null)]
    [InlineData("both", 5, 5, 5)]               // 填了天數，兩邊相同
    [InlineData("both", 1, 1, 0)]               // 小於 1 當 1 天，起日不晚於迄日
    [InlineData("both", 1, 1, -3)]
    public void 重新分析預覽_兩邊各自的起訖日與天數(string scope, int? netiqDays, int? localDays, int? typed)
    {
        var site = new WebHost { HostId = 90, HostName = Environment.MachineName, Source = "local", Active = scope != "netiq" };
        var controller = Controller(scope == "local" ? Array.Empty<long>() : new long[] { 1 }, site);

        var data = controller.RunPreview("all", null, null, onlyMissingOrFailed: false, backfillDays: typed).Data!;

        string? From(int? days) => days is { } d ? DateTime.Today.AddDays(-d).ToString("yyyy-MM-dd") : null;
        Assert.Equal(DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"), data.RerunTo);
        Assert.Equal((From(netiqDays), netiqDays), (data.RerunFrom, data.RerunDays));
        Assert.Equal((From(localDays), localDays), (data.LocalRerunFrom, data.LocalRerunDays));
    }

    private FakeHostStore? _lastHosts;

    private ScheduleController Controller(IEnumerable<long> ids, WebHost? extra = null)
    {
        var hosts = new FakeHostStore();
        _lastHosts = hosts;
        if (extra != null) hosts.Upsert(extra);
        foreach (var id in ids)
            hosts.Upsert(new WebHost
            {
                HostId = id,
                HostName = "preview-host-" + id,
                IpAddress = $"10.0.0.{id}",
                Os = WebHost.OsWindows,
                SentinelId = 1,
                NetiqServer = "S1",
                Source = "netiq",
                Active = true
            });
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { SentinelId = 1, Name = "S1", BaseUrl = "https://x", Username = "u", PasswordEnc = "p", Active = true });
        var settings = new FakeSystemSettingsStore();
        return new ScheduleController(
            new ScheduleOptionsStore(_backend.Blob("schedule_options")), null!, new SchedulerRunState(),
            hosts, sentinels, new RecordingAuditService(), new FakeCurrentUser(), new FakeUserStore(),
            _backend.RecordStore(), settings, new UserDisplayNameService(settings), null!, new AiAnalysisRunState(),
            storageBackend: _backend);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
