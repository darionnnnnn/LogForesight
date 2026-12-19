using System.Net;
using System.Net.Sockets;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Service;
using LogForesight.Tests.TestDoubles;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 86 輪 A1：PRTG 請求的逾時要分得出「建立連線逾時」（請求還沒送到 PRTG，快照可換新 client 重試）
/// 與「等候回應逾時」（PRTG 慢，不重試）。以真實 <see cref="SocketsHttpHandler"/> 連本機埠驗證，不靠替身猜例外形狀。
/// </summary>
public class PrtgConnectPhaseTimeoutTests
{
    private static PrtgClient Client(string url, int timeoutSeconds, HttpMessageHandler handler) =>
        new(url, "token123", timeoutSeconds, true, handler, PrtgAuthModes.Token, "", "", "",
            new PrtgRequestBudget(new AcceleratedPrtgClock()));

    private static SocketsHttpHandler Handler(TimeSpan connectTimeout) => new()
    {
        ConnectTimeout = connectTimeout,
        AllowAutoRedirect = false
    };

    [Fact]
    public async Task 交握等不到伺服器回應_標為建立連線逾時_訊息是建立連線的專屬說明()
    {
        using var listener = new SilentTcpListener();
        using var handler = Handler(TimeSpan.FromMilliseconds(300));
        using var client = Client($"https://127.0.0.1:{listener.Port}", 5, handler);

        var ex = await Assert.ThrowsAsync<PrtgClientException>(() => client.GetJsonAsync("api/table.json?content=sensors"));

        Assert.Equal(PrtgFailureKind.Timeout, ex.Kind);
        Assert.True(ex.IsConnectPhase);
        Assert.Contains(PrtgFailureText.ConnectTimeout, ex.Message);
        Assert.DoesNotContain("逾時設定", ex.Message);
    }

    [Fact]
    public async Task 連線已建立但回應太慢_是等候回應逾時_不標為建立連線()
    {
        using var listener = new SilentTcpListener();
        using var handler = Handler(TimeSpan.FromMilliseconds(300));
        // http：TCP 一連上就算建立連線完成，之後伺服器不回應，到請求逾時（1 秒）才失敗
        using var client = Client($"http://127.0.0.1:{listener.Port}", 1, handler);

        var ex = await Assert.ThrowsAsync<PrtgClientException>(() => client.GetJsonAsync("api/table.json?content=sensors"));

        Assert.Equal(PrtgFailureKind.Timeout, ex.Kind);
        Assert.False(ex.IsConnectPhase);
        Assert.Contains(PrtgFailureText.Timeout, ex.Message);
    }

    [Fact]
    public async Task 請求逾時不大於連線逾時_兩者分不開_一律不標為建立連線()
    {
        using var listener = new SilentTcpListener();
        using var handler = Handler(TimeSpan.FromSeconds(2));
        using var client = Client($"https://127.0.0.1:{listener.Port}", 1, handler);

        var ex = await Assert.ThrowsAsync<PrtgClientException>(() => client.GetJsonAsync("api/table.json?content=sensors"));

        Assert.Equal(PrtgFailureKind.Timeout, ex.Kind);
        Assert.False(ex.IsConnectPhase);
    }

    [Fact]
    public async Task 呼叫端取消_往外擲取消_不包成失敗()
    {
        using var listener = new SilentTcpListener();
        using var handler = Handler(TimeSpan.FromSeconds(5));
        using var client = Client($"https://127.0.0.1:{listener.Port}", 10, handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetJsonAsync("api/table.json?content=sensors", cts.Token));
    }

    private sealed class ThrowingHandler(Exception toThrow) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw toThrow;
    }

    [Fact]
    public async Task 替身處理常式擲出的逾時_不是真實連線池_不標為建立連線()
    {
        // 既有測試以替身處理常式「立即擲 TaskCanceledException」模擬 HttpClient 逾時；只有真實連線池會有連線逾時，它們的語意（等候回應逾時）不變
        using var client = Client("https://prtg.example.com", 30,
            new ThrowingHandler(new TaskCanceledException("timeout", new TimeoutException())));

        var ex = await Assert.ThrowsAsync<PrtgClientException>(() => client.GetJsonAsync("api/table.json?content=sensors"));

        Assert.Equal(PrtgFailureKind.Timeout, ex.Kind);
        Assert.False(ex.IsConnectPhase);
        Assert.Contains(PrtgFailureText.Timeout, ex.Message);
    }

    [Fact]
    public void 失敗說明_三種傳輸失敗各自的文字()
    {
        Assert.Equal(PrtgFailureText.ConnectTimeout, PrtgFailureText.ForTransport(PrtgFailureKind.Timeout, connectPhase: true));
        Assert.Equal(PrtgFailureText.Timeout, PrtgFailureText.ForTransport(PrtgFailureKind.Timeout));
        Assert.Equal(PrtgFailureText.Unreachable, PrtgFailureText.ForTransport(PrtgFailureKind.Transport, connectPhase: true));
        Assert.DoesNotContain("逾時設定", PrtgFailureText.ConnectTimeout);
    }

    [Theory]
    // 連線逾時 10 秒、請求逾時 60 秒：中點 35 秒
    [InlineData(10, 60, 2_000, true)]     // 並行請求收到別的連線嘗試的失敗，短於連線逾時
    [InlineData(10, 60, 10_050, true)]    // 連線逾時剛到
    [InlineData(10, 60, 34_999, true)]
    [InlineData(10, 60, 35_000, false)]   // 中點起算等候回應逾時
    [InlineData(10, 60, 59_990, false)]   // 請求逾時的計時器早幾毫秒觸發：仍是等候回應逾時
    [InlineData(10, 60, 60_000, false)]
    [InlineData(10, 11, 10_050, true)]    // 兩個逾時只差 1 秒也分得開
    [InlineData(10, 11, 10_990, false)]
    [InlineData(10, 10, 5_000, false)]    // 請求逾時不大於連線逾時：分不開
    [InlineData(10, 5, 4_990, false)]
    public void 經過時間_落在兩個逾時的中點之前才算建立連線逾時(int connectSeconds, int requestSeconds, int spentMs, bool expected) =>
        Assert.Equal(expected, PrtgClient.ElapsedIndicatesConnectPhase(
            TimeSpan.FromSeconds(connectSeconds), TimeSpan.FromSeconds(requestSeconds), TimeSpan.FromMilliseconds(spentMs)));

    [Fact]
    public void 經過時間_連線逾時不設限時不算建立連線逾時() =>
        Assert.False(PrtgClient.ElapsedIndicatesConnectPhase(
            System.Threading.Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1)));

    [Fact]
    public async Task 分頁查詢_建立連線逾時仍算可重試的逾時()
    {
        using var listener = new SilentTcpListener();
        using var handler = Handler(TimeSpan.FromMilliseconds(300));
        using var client = Client($"https://127.0.0.1:{listener.Port}", 5, handler);
        var ex = await Assert.ThrowsAsync<PrtgClientException>(() => client.GetJsonAsync("api/table.json?content=sensors"));

        // PrtgTablePager 的可重試判斷只看 Kind（Timeout／Transport／EmptyPage）
        Assert.Equal(PrtgFailureKind.Timeout, ex.Kind);
        Assert.True(ex.IsConnectPhase);
    }
}
