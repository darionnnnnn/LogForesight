using LogForesight.Core.Analysis;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 詢問 AI 的佇列：名額、先後、擁有者、取消、離線、過期、冷卻、計數。
/// AI 由 <see cref="ScriptedAi"/> 逐題控制何時回、時間由可撥的時鐘推進，不靠等待。
/// </summary>
public sealed class AiQuestionQueueTests : IDisposable
{
    private readonly CountingClock _clock = new();
    private readonly ScriptedAi _ai = new();
    private readonly AiRequestGate _gate;
    private readonly AiQuestionQueue _queue;

    public AiQuestionQueueTests()
    {
        _gate = new AiRequestGate(() => 1, timeProvider: _clock);
        _queue = new AiQuestionQueue(_ai, _gate, _clock);
    }

    public void Dispose() => _queue.Dispose();

    // ── 名額與先後 ──────────────────────────────────────────────

    [Fact]
    public async Task 連送七人_前二執行_三到六依序排隊_第七人被告知稍後再試_完成順序等於送出順序()
    {
        var sent = Enumerable.Range(1, 6).Select(n => Ask(n)).ToList();

        Assert.Equal(new[] { "running", "running", "queued", "queued", "queued", "queued" }, sent.Select(q => q.State));
        Assert.Equal(new[] { 0, 0, 1, 2, 3, 4 }, sent.Select(q => q.Position));
        var full = Assert.Throws<DomainException>(() => _queue.Reserve(7));
        Assert.Equal(ApiErrorCodes.AiQueueFull, full.Code);
        Assert.Equal("現在問的人比較多，請稍後再試", full.Message);

        await _ai.Started("q1");
        await _ai.Started("q2");
        for (var n = 1; n <= 6; n++)
        {
            // 前一題完成後輪到的一定是最早送出的那一題
            Assert.Equal(Math.Min(n + 1, 6), _ai.StartedCount);
            _ai.Reply("q" + n, "回答" + n);
            await Until(() => State(n, sent[n - 1].Id) == "done");
            Assert.Equal("回答" + n, _queue.Get(n, sent[n - 1].Id)!.Answer!.Text);
            if (n + 2 <= 6) await _ai.Started("q" + (n + 2));
            for (var waiting = n + 3; waiting <= 6; waiting++)
                Assert.Equal(waiting - n - 2, _queue.Get(waiting, sent[waiting - 1].Id)!.Position);
        }
        Assert.Equal(0, _queue.ActiveCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 同一人第二題被擋並說明_排隊中與執行中都算_完成後可再問(bool queued)
    {
        if (queued) { Ask(8); Ask(9); }
        var first = Ask(1);
        Assert.Equal(queued ? "queued" : "running", first.State);

        var blocked = Assert.Throws<DomainException>(() => _queue.Reserve(1));
        Assert.Equal(ApiErrorCodes.AiQuestionPending, blocked.Code);
        Assert.Contains("還有一題在處理中", blocked.Message);

        if (queued) return;
        _ai.Reply("q1", "好");
        await Until(() => State(1, first.Id) == "done");
        _queue.Reserve(1).Dispose();
    }

    [Fact]
    public void 占位後沒有送出_釋放就還名額_釋放兩次也只還一次()
    {
        var places = Enumerable.Range(1, 6).Select(n => _queue.Reserve(n)).ToList();
        Assert.Throws<DomainException>(() => _queue.Reserve(7));

        places[0].Dispose();
        places[0].Dispose();

        _queue.Reserve(7);
        Assert.Throws<DomainException>(() => _queue.Reserve(8));
    }

    [Fact]
    public void 送出後釋放占位_題目不受影響()
    {
        AiQuestionDto sent;
        using (var place = _queue.Reserve(1)) sent = place.Submit(Brief("q1"));
        Assert.Equal("running", State(1, sent.Id));
    }

    [Fact]
    public void 前端題號_備料中就查得到_別人用同一個編號互不影響()
    {
        using var mine = _queue.Reserve(1, "same");
        Assert.Equal("running", State(1, "same"));
        Assert.Null(_queue.Get(2, "same"));

        using var other = _queue.Reserve(2, "same");
        Assert.True(_queue.Cancel(2, "same"));
        Assert.Equal("running", State(1, "same"));
        Assert.Equal("same", mine.Submit(Brief("q1")).Id);
    }

    [Fact]
    public void 備料中取消_名額立即讓出_備料完也不會再排進去()
    {
        using var place = _queue.Reserve(1, "a");
        Assert.True(_queue.Cancel(1, "a"));
        Assert.Equal(0, _queue.ActiveCount);

        using var next = _queue.Reserve(1, "b");
        Assert.Throws<DomainException>(() => place.Submit(Brief("q1")));
        place.Dispose();
        Assert.Equal(1, _queue.ActiveCount);
        Assert.Null(_queue.Get(1, "a"));
    }

    // ── 擁有者 ──────────────────────────────────────────────

    [Fact]
    public async Task 別人的編號查不到也取消不了_完成前後都一樣()
    {
        var mine = Ask(1);
        Assert.Null(_queue.Get(2, mine.Id));
        Assert.False(_queue.Cancel(2, mine.Id));
        Assert.Null(_queue.Get(1, "no-such-id"));
        Assert.False(_queue.Cancel(1, "no-such-id"));

        _ai.Reply("q1", "秘密");
        await Until(() => State(1, mine.Id) == "done");
        Assert.Null(_queue.Get(2, mine.Id));
        Assert.False(_queue.Cancel(2, mine.Id));
        Assert.Equal("秘密", _queue.Get(1, mine.Id)!.Answer!.Text);
    }

    // ── 取消 ──────────────────────────────────────────────

    [Fact]
    public async Task 取消執行中的一題_呼叫被取消_名額立即讓給下一位()
    {
        var running = Ask(1);
        Ask(2);
        var waiting = Ask(3);
        var token = (await _ai.Started("q1")).Token;

        Assert.True(_queue.Cancel(1, running.Id));

        Assert.Equal("running", State(3, waiting.Id));
        await _ai.Started("q3");
        await Until(() => token.IsCancellationRequested);
        Assert.Null(_queue.Get(1, running.Id));
        Assert.Equal(0, _queue.GetStats().Failed);
    }

    [Fact]
    public async Task 取消排隊中的一題_後面的往前遞補_不會被執行()
    {
        Ask(1); Ask(2);
        var third = Ask(3);
        var fourth = Ask(4);

        Assert.True(_queue.Cancel(3, third.Id));
        Assert.Equal(1, _queue.Get(4, fourth.Id)!.Position);

        _ai.Reply("q1", "好");
        await _ai.Started("q4");
        Assert.False(_ai.HasStarted("q3"));
    }

    [Fact]
    public async Task 取消後才回來的結果被丟棄_名額只還一次()
    {
        _ai.IgnoreCancellation = true;   // 模擬取消的當下 AI 已經回覆
        var cancelled = Ask(1);
        Ask(2); Ask(3); Ask(4);
        var call = await _ai.Started("q1");
        Assert.True(_queue.Cancel(1, cancelled.Id));
        await _ai.Started("q3");

        _ai.Reply("q1", "遲到的回答");
        await call.Returned;
        // 第二題完成後只輪到第四題：名額若被還了兩次，第四題在這之前就會開始
        Assert.False(_ai.HasStarted("q4"));
        _ai.Reply("q2", "好");
        await _ai.Started("q4");

        Assert.Null(_queue.Get(1, cancelled.Id));
        Assert.Equal(1, _queue.GetStats().Within15Seconds);
        Assert.Equal(2, _queue.ActiveCount);
    }

    [Fact]
    public async Task 完成後才取消_結果移除_不影響別人()
    {
        var mine = Ask(1);
        Ask(2);
        _ai.Reply("q1", "好");
        await Until(() => State(1, mine.Id) == "done");

        Assert.True(_queue.Cancel(1, mine.Id));
        Assert.False(_queue.Cancel(1, mine.Id));
        Assert.Null(_queue.Get(1, mine.Id));
        Assert.Equal(1, _queue.ActiveCount);
    }

    // ── 離線與過期 ──────────────────────────────────────────────

    [Fact]
    public async Task 四十五秒沒查進度就取消並還名額_有在查的不受影響()
    {
        var gone = Ask(1);
        var here = Ask(2);
        var waiting = Ask(3);
        var token = (await _ai.Started("q1")).Token;

        _clock.Advance(TimeSpan.FromSeconds(44));
        Assert.Equal("running", State(2, here.Id));
        Assert.Equal("queued", State(3, waiting.Id));
        Assert.False(token.IsCancellationRequested);

        // 由計時器觸發，不需要任何人來查
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _ai.Started("q3");
        await Until(() => token.IsCancellationRequested);
        Assert.Null(_queue.Get(1, gone.Id));
        Assert.Equal("running", State(2, here.Id));
        Assert.Equal(2, _queue.ActiveCount);
    }

    [Fact]
    public async Task 結果保留五分鐘_查詢不延長()
    {
        var mine = Ask(1);
        _ai.Reply("q1", "好");
        await Until(() => State(1, mine.Id) == "done");

        _clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal("done", State(1, mine.Id));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(_queue.Get(1, mine.Id));
        Assert.False(_queue.Cancel(1, mine.Id));
    }

    [Fact]
    public async Task 沒有題目時計時器不再觸發()
    {
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, _clock.Callbacks);

        var mine = Ask(1);
        _ai.Reply("q1", "好");
        await Until(() => State(1, mine.Id) == "done");
        _clock.Advance(TimeSpan.FromMinutes(5));
        var afterExpiry = _clock.Callbacks;
        Assert.True(afterExpiry > 0, "前提：結果過期由計時器清掉");

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(afterExpiry, _clock.Callbacks);
    }

    [Fact]
    public async Task 保留的結果有上限_丟最舊的()
    {
        var ids = new List<string>();
        for (var n = 1; n <= AiQuestionQueue.MaxKept + 1; n++)
        {
            var sent = Ask(n);
            ids.Add(sent.Id);
            _ai.Reply("q" + n, "好");
            await Until(() => State(n, sent.Id) == "done");
            _clock.Advance(TimeSpan.FromMilliseconds(10));
        }
        Assert.Null(_queue.Get(1, ids[0]));
        Assert.Equal("done", State(2, ids[1]));
    }

    // ── 失敗與冷卻 ──────────────────────────────────────────────

    [Fact]
    public async Task 執行中連線失敗觸發冷卻_排隊的人立即收到說明()
    {
        var first = Ask(1);
        var second = Ask(2);
        var third = Ask(3);
        var fourth = Ask(4);
        await _ai.Started("q1");

        _gate.ReportNetworkFailure(AiLane.Conversation);
        _ai.Fail("q1", "Connection refused (10.0.0.9:8080)");
        await Until(() => State(1, first.Id) == "failed");

        foreach (var (user, question) in new[] { (1L, first), (3L, third), (4L, fourth) })
        {
            var dto = _queue.Get(user, question.Id)!;
            Assert.Equal("failed", dto.State);
            Assert.Equal(AiRequestGate.CooldownMessage, dto.Message);
        }
        Assert.Equal("running", State(2, second.Id));
        Assert.False(_ai.HasStarted("q3"));
        Assert.Equal(3, _queue.GetStats().Failed);
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("throw")]
    [InlineData("blank")]
    public async Task 其他失敗_給固定說明不外洩原文_後面的人照常輪到(string how)
    {
        var first = Ask(1);
        Ask(2);
        Ask(3);
        if (how == "fail") _ai.Fail("q1", "System.Net.Http secret");
        else if (how == "throw") _ai.Throw("q1", new InvalidOperationException("secret path"));
        else _ai.Reply("q1", "  ");
        await Until(() => State(1, first.Id) == "failed");

        var dto = _queue.Get(1, first.Id)!;
        Assert.Equal(AiQuestionQueue.FailedMessage, dto.Message);
        Assert.Null(dto.Answer);
        await _ai.Started("q3");
    }

    [Fact]
    public async Task 被長度上限切斷的回答_標記出來()
    {
        var mine = Ask(1);
        _ai.Complete("q1", new AiResponse { Success = true, Content = "只講到一", FinishReason = "length" });
        await Until(() => State(1, mine.Id) == "done");
        Assert.True(_queue.Get(1, mine.Id)!.Answer!.Truncated);
    }

    // ── 計數（健康頁） ──────────────────────────────────────────────

    [Fact]
    public async Task 照劇本送出後各計數與預期相同_回覆時間落在三個區間()
    {
        var a = Ask(1);
        var b = Ask(2);
        var c = Ask(3);   // 排隊
        var d = Ask(4);   // 排隊
        Ask(5); Ask(6);   // 排隊，最後取消
        Assert.Throws<DomainException>(() => _queue.Reserve(7));
        Assert.Throws<DomainException>(() => _queue.Reserve(8));

        void Poll() { for (long u = 1; u <= 6; u++) foreach (var id in _ids.Where(x => x.User == u)) _queue.Get(u, id.Id); }

        _clock.Advance(TimeSpan.FromSeconds(2));
        Poll();
        _ai.Reply("q1", "快");
        await Until(() => State(1, a.Id) == "done");
        _clock.Advance(TimeSpan.FromSeconds(18));
        Poll();
        _ai.Reply("q2", "中");
        await Until(() => State(2, b.Id) == "done");
        _clock.Advance(TimeSpan.FromSeconds(20));
        Poll();
        _ai.Reply("q3", "慢");
        await Until(() => State(3, c.Id) == "done");
        _ai.Fail("q4", "x");
        await Until(() => State(4, d.Id) == "failed");
        foreach (var u in new long[] { 5, 6 }) Assert.True(_queue.Cancel(u, _ids.Single(x => x.User == u).Id));

        var s = _queue.GetStats();
        Assert.Equal((6, 4, 2, 1), (s.Asked, s.Queued, s.RejectedFull, s.Failed));
        Assert.Equal((1, 1, 1), (s.Within15Seconds, s.Within30Seconds, s.Over30Seconds));
    }

    // ── 工具 ──────────────────────────────────────────────

    private readonly List<(long User, string Id)> _ids = new();

    private static AiBrief Brief(string name) => new("system", name, text => new AiAnswerDto { Text = text });

    private AiQuestionDto Ask(long user)
    {
        using var place = _queue.Reserve(user);
        var dto = place.Submit(Brief("q" + user));
        _ids.Add((user, dto.Id));
        return dto;
    }

    private string? State(long user, string id) => _queue.Get(user, id)?.State;

    /// <summary>等背景執行緒把已給的結果寫進佇列；逾時代表沒有發生，不是時間抓得緊</summary>
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 2000 && !done(); i++) await Task.Delay(5);
        Assert.True(done(), "等不到預期的狀態");
    }

    /// <summary>可撥的時鐘，並記錄計時器回呼次數（證明沒有題目時不空轉）</summary>
    private sealed class CountingClock : FakeTimeProvider
    {
        private int _callbacks;
        public int Callbacks => Volatile.Read(ref _callbacks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(s => { Interlocked.Increment(ref _callbacks); callback(s); }, state, dueTime, period);
    }

    /// <summary>逐題控制的 AI：以提示內容辨認是哪一題，何時回、回什麼都由測試決定</summary>
    private sealed class ScriptedAi : IWebAiService
    {
        internal sealed class Call
        {
            public readonly TaskCompletionSource<CancellationToken> StartedSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<AiResponse> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource ReturnedSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token => StartedSource.Task.Result;
            public Task Returned => ReturnedSource.Task;
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Call> _calls = new();
        public bool Available => true;
        public bool IgnoreCancellation { get; set; }
        public int StartedCount => _calls.Values.Count(c => c.StartedSource.Task.IsCompleted);

        private Call Of(string name) => _calls.GetOrAdd(name, _ => new Call());
        public bool HasStarted(string name) => Of(name).StartedSource.Task.IsCompleted;

        public async Task<Call> Started(string name)
        {
            await Of(name).StartedSource.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return Of(name);
        }

        public void Complete(string name, AiResponse response) => Of(name).Result.SetResult(response);
        public void Reply(string name, string text) => Complete(name, new AiResponse { Success = true, Content = text });
        public void Fail(string name, string error) => Complete(name, new AiResponse { Success = false, Error = error });
        public void Throw(string name, Exception ex) => Of(name).Result.SetException(ex);

        public async Task<AiResponse> AskAsync(string systemPrompt, string userPrompt, string label, CancellationToken ct)
        {
            var call = Of(userPrompt);
            call.StartedSource.TrySetResult(ct);
            try { return await (IgnoreCancellation ? call.Result.Task : call.Result.Task.WaitAsync(ct)); }
            finally { call.ReturnedSource.TrySetResult(); }
        }

        public Task<T?> GenerateAsync<T>(string cacheKey, string systemPrompt, string userPrompt) where T : class => Task.FromResult<T?>(null);
        public Task<string?> ChatOnceAsync(string systemPrompt, string userPrompt) => Task.FromResult<string?>(null);
    }
}
