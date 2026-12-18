using System.Net;
using System.Net.Sockets;

namespace LogForesight.Tests.TestDoubles;

/// <summary>
/// 只接受 TCP、之後什麼都不回的本機埠：https 的 TLS 交握永遠等不到伺服器回應（建立連線逾時），
/// http 則是連線已建立、等不到回應（等候回應逾時）。用來以真實 <see cref="SocketsHttpHandler"/> 重現兩種逾時。
/// </summary>
internal sealed class SilentTcpListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _accepted = new();
    private readonly CancellationTokenSource _stop = new();

    public SilentTcpListener()
    {
        _listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var c = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_accepted) _accepted.Add(c);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        });
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string HttpsUrl => $"https://127.0.0.1:{Port}";

    /// <summary>連線逾時設得很短的真實處理常式，讓建立連線逾時在測試裡幾百毫秒內發生。</summary>
    public static SocketsHttpHandler ShortConnectTimeoutHandler(TimeSpan connectTimeout) => new()
    {
        ConnectTimeout = connectTimeout,
        AllowAutoRedirect = false
    };

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_accepted) foreach (var c in _accepted) c.Dispose();
        _stop.Dispose();
    }
}
