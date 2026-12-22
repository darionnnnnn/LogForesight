using System.Net;
using System.Text.Json.Nodes;
using LogForesight.Core.Configuration;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LogForesight.Tests;

/// <summary>新建資料庫時寫入一份 AI 位址為空的初始設定；既有資料庫一律不碰。</summary>
public sealed class NewDatabaseInitialSettingsTests : IDisposable
{
    private const string Key = "system_settings";
    private const string FactoryUrl = "http://localhost:8080";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lf-initsettings-" + Guid.NewGuid().ToString("N"));

    public NewDatabaseInitialSettingsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* 暫存目錄刪不掉不影響結論 */ }
    }

    private StorageBackend Open() => new(
        new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_root, "s.db")}" }, _root);

    private static SystemSettingsStore Store(StorageBackend backend) => new(backend.Blob(Key));

    [Fact]
    public void 新資料庫的AI位址為空_且不算存過設定()
    {
        var settings = Store(Open()).Get();

        Assert.Equal("", settings.AiBaseUrl);
        Assert.Null(settings.UpdatedAt);
        Assert.Equal(new LogForesight.Core.Models.SystemSettings().Revision, settings.Revision);

        var runtime = new AppSettings();
        RuntimeSettingsResolver.ApplySystemSettingsOverrides(runtime, Store(Open()));
        Assert.Equal("", runtime.Ai.BaseUrl);
    }

    [Fact]
    public async Task 新資料庫為尚未設定_填了連不到才是連線失敗()
    {
        var store = Store(Open());
        using var client = new HttpClient(new FailingHandler());
        var probe = new AiProbeService(store, client);

        Assert.Equal(AiProbeStatus.NotConfigured, (await probe.RefreshAsync()).Status);

        store.Update(s => s.AiBaseUrl = "http://ai.example.test:9000");
        Assert.Equal(AiProbeStatus.Failed, (await probe.RefreshAsync()).Status);
    }

    public static TheoryData<string> OldDatabases => new() { "saved", "never-saved", "no-field" };

    [Theory]
    [MemberData(nameof(OldDatabases))]
    public void 既有資料庫啟動後有效位址不變_連續兩次相同(string shape)
    {
        var blob = Open().Blob(Key);
        using (var ctx = Open().CreateContext())
        {
            ctx.Blobs.RemoveRange(ctx.Blobs.Where(b => b.BlobKey == Key));
            ctx.SaveChanges();
        }
        var expected = shape == "saved" ? "http://ai.example.test:9000" : FactoryUrl;
        if (shape == "saved")
            new SystemSettingsStore(blob).Update(s => s.AiBaseUrl = expected);
        else if (shape == "no-field")
            blob.Mutate(_ => (new JsonObject { ["MailEnabled"] = false }.ToJsonString(), true));
        var before = blob.Read();

        for (var start = 0; start < 2; start++)
        {
            var store = Store(Open());
            Assert.Equal(expected, store.Get().AiBaseUrl);
            var runtime = new AppSettings();
            RuntimeSettingsResolver.ApplySystemSettingsOverrides(runtime, store);
            Assert.Equal(expected, runtime.Ai.BaseUrl);
        }
        Assert.Equal(before, blob.Read());
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
    }
}
