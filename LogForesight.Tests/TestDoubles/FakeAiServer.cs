using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LogForesight.Tests;

/// <summary>
/// 本機假 AI（chat completions）：走真的 WebAiService 與 AIService 時用，看得到「送給 AI 的是什麼」並控制它多久回覆。
/// 請求並行處理；<see cref="OneAtATime"/> 模擬一次只算一題的模型主機。
/// 畫面測試用的對應工具是 <c>tools/fake-ai.mjs</c>。
/// </summary>
internal sealed class FakeAiServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _single = new(1, 1);
    private readonly ConcurrentQueue<FakeAiPrompt> _prompts = new();
    private readonly ConcurrentDictionary<Task, byte> _handlers = new();
    private readonly Task _loop;
    private readonly object _lock = new();
    private int _requests;
    private int _active;
    private int _maxActive;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>每次回的內容；<see cref="Respond"/> 有值時以它為準</summary>
    public volatile string Content;

    /// <summary>依提示決定回什麼</summary>
    public Func<FakeAiPrompt, string>? Respond { get; set; }

    /// <summary>回覆前等多久</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>放行前，處理中的請求都停著。要證明「同時在處理」就等兩題都到齊再放行，不靠延遲長短：機器一慢就不會重疊</summary>
    public Task Hold { get; set; } = Task.CompletedTask;

    /// <summary>一次只處理一題，其他的在伺服器端等</summary>
    public bool OneAtATime { get; set; }

    /// <summary>非 200 時直接回這個狀態碼</summary>
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    /// <summary>finish_reason；「length」代表被長度上限切斷</summary>
    public string FinishReason { get; set; } = "stop";

    public int Requests => Volatile.Read(ref _requests);

    /// <summary>同一時間處理中的請求數，歷來最大值；一次只處理一題時，還在排隊的不算</summary>
    public int MaxConcurrent { get { lock (_lock) return _maxActive; } }

    /// <summary>目前處理中的請求數</summary>
    public int Active { get { lock (_lock) return _active; } }

    /// <summary>收到的提示，依到達順序</summary>
    public IReadOnlyList<FakeAiPrompt> Prompts => _prompts.ToArray();

    public FakeAiServer(string content = "假 AI 回覆")
    {
        Content = content;
        (_listener, Port) = LoopbackHttpListener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                var handler = Task.Run(() => HandleAsync(context));
                _handlers.TryAdd(handler, 0);
                _ = handler.ContinueWith(done => _handlers.TryRemove(done, out _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) { }
        catch (HttpListenerException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var prompt = Parse(await reader.ReadToEndAsync(_stop.Token));
            _prompts.Enqueue(prompt);
            Interlocked.Increment(ref _requests);
            if (OneAtATime) await _single.WaitAsync(_stop.Token);
            lock (_lock) _maxActive = Math.Max(_maxActive, ++_active);
            try
            {
                await Hold.WaitAsync(_stop.Token);
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, _stop.Token);
            }
            finally
            {
                lock (_lock) _active--;
                if (OneAtATime) _single.Release();
            }

            context.Response.StatusCode = (int)Status;
            if (Status == HttpStatusCode.OK)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = Respond?.Invoke(prompt) ?? Content }, finish_reason = FinishReason } },
                    usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 }
                });
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, _stop.Token);
            }
            context.Response.Close();
        }
        catch (OperationCanceledException) { }
        // 呼叫端已取消或替身已關閉：連線不在了，沒有要回的對象
        catch (HttpListenerException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    private static FakeAiPrompt Parse(string body)
    {
        using var json = JsonDocument.Parse(body);
        string Of(string role) => string.Join("\n", json.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == role).Select(m => m.GetProperty("content").GetString()));
        return new FakeAiPrompt(Of("system"), Of("user"));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
        try { Task.WaitAll([_loop, .. _handlers.Keys], TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _single.Dispose();
        _stop.Dispose();
    }
}

/// <summary>假 AI 收到的一次提示</summary>
internal sealed record FakeAiPrompt(string System, string User);
