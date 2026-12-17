using System.Net;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using LogForesight.Tests.TestDoubles;
using Xunit;

namespace LogForesight.Tests;

/// <summary>資源守門不等待的「現在忙不忙」判定（第 82 輪批次 B3）：沿用同一組門檻與量測，不睡眠。</summary>
public sealed class PrtgResourceGuardIsBusyTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public string Cpu { get; set; } = "95 %";
        public int Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            var json = $"{{\"sensors\":[{{\"objid\":9001,\"device\":\"D\",\"sensor\":\"CPU\",\"status\":\"Up\",\"lastvalue\":\"{Cpu}\"}}]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Quiet : IRunConsole
    {
        public void WriteLine(string message = "") { }
    }

    private static (PrtgResourceGuard Guard, Handler Handler, DateTime[] Clock) Build(bool enabled, int strikes, int checkSeconds)
    {
        var handler = new Handler();
        var client = new PrtgClient("https://prtg.example.com", "token123", 30, true, handler, PrtgAuthModes.Token, "", "", "",
            new PrtgRequestBudget(new AcceleratedPrtgClock()));
        var settings = new SystemSettings
        {
            PrtgResourceGuardEnabled = enabled, PrtgResourceGuardStrikes = strikes,
            PrtgResourceGuardCheckSeconds = checkSeconds, PrtgResourceGuardCpuPercent = 80
        };
        var clock = new[] { new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc) };
        var guard = new PrtgResourceGuard(client, settings,
            new PrtgResourceGuardTargetResult([9001], new Dictionary<long, string> { [9001] = "cpu" }),
            new BatchRunRecorder(null, "test", []), new Quiet(), null)
        {
            UtcNow = () => clock[0],
            DelayAsync = (_, _) => throw new InvalidOperationException("不等待判定不得睡眠")
        };
        return (guard, handler, clock);
    }

    [Fact]
    public async Task 未啟用_不忙且零請求()
    {
        var (guard, handler, _) = Build(enabled: false, strikes: 1, checkSeconds: 0);
        Assert.False(await guard.IsBusyAsync(CancellationToken.None));
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task 連續超標達strikes才算忙_回落立刻不忙_全程不睡眠()
    {
        var (guard, handler, clock) = Build(enabled: true, strikes: 2, checkSeconds: 60);

        Assert.False(await guard.IsBusyAsync(CancellationToken.None));   // 第 1 次超標：未達門檻
        clock[0] = clock[0].AddSeconds(60);
        Assert.True(await guard.IsBusyAsync(CancellationToken.None));    // 第 2 次：達門檻
        clock[0] = clock[0].AddSeconds(60);
        handler.Cpu = "10 %";
        Assert.False(await guard.IsBusyAsync(CancellationToken.None));   // 回落
    }

    [Fact]
    public async Task 量測間隔內重複呼叫回上次結論_不另打PRTG()
    {
        var (guard, handler, clock) = Build(enabled: true, strikes: 1, checkSeconds: 60);

        Assert.True(await guard.IsBusyAsync(CancellationToken.None));
        clock[0] = clock[0].AddSeconds(30);
        handler.Cpu = "10 %";
        Assert.True(await guard.IsBusyAsync(CancellationToken.None));    // 仍在量測間隔內：沿用上次結論
        Assert.Equal(1, handler.Count);

        clock[0] = clock[0].AddSeconds(31);
        Assert.False(await guard.IsBusyAsync(CancellationToken.None));
        Assert.Equal(2, handler.Count);
    }
}
