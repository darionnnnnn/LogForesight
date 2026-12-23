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

    [Theory]
    [InlineData(false, 300, 550)]
    [InlineData(true, 600, int.MaxValue)]
    public async Task 一次只處理一題時兩題依序完成(bool oneAtATime, int atLeastMs, int belowMs)
    {
        using var server = new FakeAiServer { Delay = TimeSpan.FromMilliseconds(300), OneAtATime = oneAtATime };
        using var first = Client(server);
        using var second = Client(server);
        await first.ChatAsync("暖身");
        var watch = Stopwatch.StartNew();

        await Task.WhenAll(first.ChatAsync("甲"), second.ChatAsync("乙"));

        Assert.Equal(2, server.MaxConcurrent);
        Assert.True(watch.ElapsedMilliseconds >= atLeastMs - 20, $"{watch.ElapsedMilliseconds} 毫秒，太快");
        if (oneAtATime) return;
        Assert.True(watch.ElapsedMilliseconds < belowMs + 1500, $"{watch.ElapsedMilliseconds} 毫秒，沒有並行處理");
    }
}
