using System.Net;
using System.Net.Sockets;
using LogForesight.Core.Analysis;
using LogForesight.Core.Configuration;
using LogForesight.Core.Persistence;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>對話車道：走真的 WebAiService、AIService 與閘道，對著本機假 AI 驗證同時兩題、各車道的等待與取消</summary>
public sealed class AiConversationLaneTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lf-ai-lane-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;

    public AiConversationLaneTests()
    {
        Directory.CreateDirectory(_directory);
        _backend = new StorageBackend(new StorageSettings { Type = "Sqlite" }, _directory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { /* SQLite 連線池可能仍占用檔案 */ }
    }

    [Fact]
    public async Task 兩題對話同時送到AI()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new FakeAiServer("好") { Hold = release.Task };
        var ai = WebAi(server.Port, new AiRequestGate(() => 1));

        var replies = Task.WhenAll(Ask(ai, "甲"), Ask(ai, "乙"));
        await Until(() => server.Active == 2);
        release.SetResult();

        Assert.All(await replies, r => Assert.True(r.Success, r.Error));
    }

    [Fact]
    public async Task 模型主機一次只處理一題_兩題都成功()
    {
        using var server = new FakeAiServer("好") { Delay = TimeSpan.FromMilliseconds(300), OneAtATime = true };
        var ai = WebAi(server.Port, new AiRequestGate(() => 1));

        var replies = await Task.WhenAll(Ask(ai, "甲"), Ask(ai, "乙"));

        Assert.All(replies, r => Assert.True(r.Success, r.Error));
    }

    [Fact]
    public void 等待上限_小卡片5秒_對話30秒()
    {
        var gate = new AiRequestGate(() => 1);
        Assert.Equal(TimeSpan.FromSeconds(5), gate.InteractiveMaxWait);
        Assert.Equal(TimeSpan.FromSeconds(30), gate.ConversationMaxWait);
    }

    /// <summary>等待時間按比例縮短：小卡片 0.2 秒就放棄，對話等到名額空出來</summary>
    [Fact]
    public async Task 小卡片佔滿名額_小卡片放棄_對話等到名額後成功()
    {
        using var server = new FakeAiServer("好");
        var gate = new AiRequestGate(() => 1, interactiveMaxWait: TimeSpan.FromMilliseconds(200));
        var ai = WebAi(server.Port, gate);
        var card1 = await gate.EnterAsync(AiLane.Interactive, CancellationToken.None);
        using var card2 = await gate.EnterAsync(AiLane.Interactive, CancellationToken.None);

        var conversation = Ask(ai, "甲");
        Assert.Null(await ai.ChatOnceAsync("s", "小卡片"));   // 等到自己的上限才回來，此時對話仍在等
        Assert.False(conversation.IsCompleted);
        card1.Dispose();

        var reply = await conversation;
        Assert.True(reply.Success, reply.Error);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task 對話佔滿名額_小卡片等到自己的上限就放棄_對話不受影響()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new FakeAiServer("好") { Hold = release.Task };
        var gate = new AiRequestGate(() => 1, interactiveMaxWait: TimeSpan.FromMilliseconds(200));
        var ai = WebAi(server.Port, gate);
        var conversations = new[] { Ask(ai, "甲"), Ask(ai, "乙") };
        await Until(() => server.Active == 2);

        Assert.Null(await ai.ChatOnceAsync("s", "小卡片"));
        Assert.All(conversations, c => Assert.False(c.IsCompleted));

        release.SetResult();
        Assert.All(await Task.WhenAll(conversations), r => Assert.True(r.Success, r.Error));
        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task 背景讓路給對話()
    {
        var gate = new AiRequestGate(() => 4);
        var conversation = await gate.EnterAsync(AiLane.Conversation, CancellationToken.None);
        var background = gate.EnterAsync(AiLane.Background, CancellationToken.None);
        Assert.False(background.IsCompleted);

        conversation.Dispose();
        (await background.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task 對話連不上AI_開啟冷卻_下一題立即失敗不再連線()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var gate = new AiRequestGate(() => 1);
        var ai = WebAi(port, gate);

        Assert.False((await Ask(ai, "甲")).Success);
        Assert.True(gate.InteractiveCoolingDown);
        Assert.Equal(AiRequestGate.CooldownMessage, (await Ask(ai, "乙")).Error);
    }

    /// <summary>重試會讓一題占著名額兩倍的時間；換設定後舊的連線也只多留兩分鐘</summary>
    [Fact]
    public async Task AI回伺服器錯誤_只送一次不重試()
    {
        using var server = new FakeAiServer("好") { Status = HttpStatusCode.InternalServerError };
        var ai = WebAi(server.Port, new AiRequestGate(() => 1));

        Assert.False((await Ask(ai, "甲")).Success);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task 回覆被長度上限切斷_帶得出來()
    {
        using var server = new FakeAiServer("只講到一") { FinishReason = "length" };
        var ai = WebAi(server.Port, new AiRequestGate(() => 1));
        Assert.True((await Ask(ai, "甲")).Truncated);

        server.FinishReason = "stop";
        Assert.False((await Ask(ai, "乙")).Truncated);
    }

    /// <summary>取消不只是不等：到 AI 主機的連線要真的斷開，模型才不會替沒人要的回答繼續算</summary>
    [Fact]
    public async Task 從佇列取消執行中的一題_到AI的連線真的中斷()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var gate = new AiRequestGate(() => 1);
            var ai = WebAi(((IPEndPoint)listener.LocalEndpoint).Port, gate);
            using var queue = new AiQuestionQueue(ai, gate, TimeProvider.System);
            using var place = queue.Reserve(1);
            var sent = place.Submit(new AiBrief("s", "u", text => new() { Text = text }));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = connection.GetStream();
            var buffer = new byte[4096];
            Assert.True(await stream.ReadAsync(buffer, timeout.Token) > 0, "前提：請求已送到 AI 主機");

            Assert.True(queue.Cancel(1, sent.Id));

            // 讀完剩餘的請求內容後，對方關閉連線時讀到 0（或連線重設）；沒有關閉就會等到逾時
            try { while (await stream.ReadAsync(buffer, timeout.Token) > 0) { } }
            catch (IOException) { }
            Assert.False(timeout.IsCancellationRequested);
            Assert.False(gate.InteractiveCoolingDown, "使用者取消不是 AI 故障");
        }
        finally { listener.Stop(); }
    }

    private static Task<AiResponse> Ask(IWebAiService ai, string question) =>
        ai.AskAsync("system", question, "test", CancellationToken.None);

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 2000 && !done(); i++) await Task.Delay(5);
        Assert.True(done(), "等不到預期的狀態");
    }

    private WebAiService WebAi(int port, IAiRequestGate gate)
    {
        var settings = new FakeSystemSettingsStore();
        settings.Update(value =>
        {
            value.AiProvider = AiProviders.Local;
            value.AiBaseUrl = $"http://127.0.0.1:{port}";
            value.AiModel = "test-model";
        });
        return new WebAiService(new AiCacheStore(_backend.Blob("ai_cache")), settings, new AiUsageStore(_backend.Blob("ai_usage")), gate);
    }
}
