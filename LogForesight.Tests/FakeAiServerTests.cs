using System.Diagnostics;
using System.Net;
using LogForesight.Core.Analysis;
using Xunit;

namespace LogForesight.Tests;

/// <summary>假 AI 本身要可信：後面的對話、佇列與授權驗收都靠它判斷「送了什麼、同時幾題、等了多久」。</summary>
public class FakeAiServerTests
{
    private static AIService Client(FakeAiServer server) => new(new AiSettings
    {
        Provider = LogForesight.Core.Configuration.AiProviders.Local,
        BaseUrl = server.BaseUrl,
        Model = "test-model",
        TimeoutSeconds = 30,
        RetryCount = 0,
        RetryDelaySeconds = 0
    }, NullAiRequestGate.Instance);

    [Fact]
    public async Task 記下的提示與送出的逐字相同()
    {
        using var server = new FakeAiServer("收到");
        using var ai = Client(server);
        const string system = "系統：只用繁體中文\n第二行";
        const string user = "主機 DC-01「登入失敗」\t<b>&\"引號\"</b> 😀";

        var reply = await ai.ChatAsync(user, system);

        Assert.True(reply.Success, reply.Error);
        Assert.Equal("收到", reply.Content);
        var prompt = Assert.Single(server.Prompts);
        Assert.Equal(system, prompt.System);
        Assert.Equal(user, prompt.User);
    }

    [Fact]
    public async Task 設延遲時到時間才回()
    {
        using var server = new FakeAiServer { Delay = TimeSpan.FromSeconds(1) };
        using var ai = Client(server);
        var watch = Stopwatch.StartNew();

        Assert.True((await ai.ChatAsync("問")).Success);

        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(950), $"只等了 {watch.ElapsedMilliseconds} 毫秒");
    }

    [Fact]
    public async Task 設失敗時走既有降級()
    {
        using var server = new FakeAiServer { Status = HttpStatusCode.InternalServerError };
        using var ai = Client(server);

        Assert.False((await ai.ChatAsync("問")).Success);
        Assert.Equal(1, server.Requests);
    }

    /// <summary>數同時在處理幾題，不比花了多久：慢的機器上並行處理也會超過依序處理該花的時間</summary>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task 一次只處理一題時兩題依序完成(bool oneAtATime, int together)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new FakeAiServer { Hold = release.Task, Delay = TimeSpan.FromMilliseconds(100), OneAtATime = oneAtATime };
        using var first = Client(server);
        using var second = Client(server);

        var replies = Task.WhenAll(first.ChatAsync("甲"), second.ChatAsync("乙"));
        for (var i = 0; i < 2000 && (server.Requests < 2 || server.Active < together); i++) await Task.Delay(5);
        release.SetResult();

        Assert.All(await replies, r => Assert.True(r.Success, r.Error));
        Assert.Equal(together, server.MaxConcurrent);
    }
}
