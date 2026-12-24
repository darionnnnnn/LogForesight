using System.Net;
using System.Net.Sockets;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 在本機挑一個空的 port 啟動 <see cref="HttpListener"/>。挑到與啟動之間 port 可能被並行的測試占走，占走就換一個再試。
/// 每次都用新的 listener：Unix 上啟動失敗的那個已經釋放，再呼叫 Start 會擲 <see cref="ObjectDisposedException"/>。
/// </summary>
internal static class LoopbackHttpListener
{
    private const int MaxAttempts = 10;

    public static (HttpListener Listener, int Port) Start(Func<int>? pickPort = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = (pickPort ?? FreePort)();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return (listener, port);
            }
            catch (HttpListenerException) when (attempt < MaxAttempts)
            {
                listener.Close();
            }
        }
    }

    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

public class LoopbackHttpListenerTests
{
    [Fact]
    public void 挑到的port被占走_換一個再試()
    {
        var (busy, used) = LoopbackHttpListener.Start();
        try
        {
            var picks = new Queue<int>([used, used, LoopbackHttpListener.FreePort()]);
            var (listener, port) = LoopbackHttpListener.Start(() => picks.Count > 0 ? picks.Dequeue() : LoopbackHttpListener.FreePort());
            try
            {
                Assert.True(listener.IsListening);
                Assert.NotEqual(used, port);
            }
            finally { listener.Close(); }
        }
        finally { busy.Close(); }
    }
}
