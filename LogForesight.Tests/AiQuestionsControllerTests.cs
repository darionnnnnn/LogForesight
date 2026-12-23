using LogForesight.Core.Analysis;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>詢問 AI 的端點：送出的檢查順序（前面擋下就不做後面的事）、名額歸還、編號只對本人有效</summary>
public sealed class AiQuestionsControllerTests : IDisposable
{
    private readonly FakeTimeProvider _clock = new();
    private readonly FakeWebAi _ai = new() { Response = "回答" };
    private readonly AiRequestGate _gate;
    private readonly AiQuestionQueue _queue;
    private readonly ManualAiThrottle _throttle = new();
    private readonly RecordingBriefer _briefer = new();

    public AiQuestionsControllerTests()
    {
        _gate = new AiRequestGate(() => 1, timeProvider: _clock);
        _queue = new AiQuestionQueue(_ai, _gate, _clock);
    }

    public void Dispose() => _queue.Dispose();

    [Fact]
    public async Task 送出後拿到編號_查得到回答()
    {
        var sent = (await For(1).Ask(Request())).Data!;
        Assert.NotEmpty(sent.Id);
        await Until(() => For(1).Get(sent.Id).Data!.State == AiQuestionStates.Done);
        Assert.Equal("回答", For(1).Get(sent.Id).Data!.Answer!.Text);
    }

    [Fact]
    public async Task 查別人的_不存在的_已取消的編號_都是同一個404()
    {
        var mine = (await For(1).Ask(Request())).Data!;
        var cancelled = (await For(3).Ask(Request())).Data!;
        Assert.True(For(3).Cancel(cancelled.Id).Success);

        var errors = new Action[]
        {
            () => For(2).Get(mine.Id), () => For(2).Cancel(mine.Id),
            () => For(1).Get("no-such-id"), () => For(1).Cancel("no-such-id"),
            () => For(3).Get(cancelled.Id), () => For(3).Cancel(cancelled.Id)
        }.Select(a => Assert.Throws<DomainException>(a)).ToList();

        Assert.All(errors, e => Assert.Equal(ApiErrorCodes.NotFound, e.Code));
        Assert.Single(errors.Select(e => e.Message).Distinct());
        Assert.NotNull(For(1).Get(mine.Id).Data);
    }

    [Fact]
    public async Task AI未設定_不檢查輸入也不備料()
    {
        _ai.Available = false;
        await Rejected(ApiErrorCodes.AiUnavailable, new AskAiRequest());
        Assert.Equal(0, _briefer.Calls);
    }

    [Fact]
    public async Task 冷卻中送出_沒有備料_沒有扣節流()
    {
        _gate.ReportNetworkFailure(AiLane.Conversation);
        for (var i = 0; i < 10; i++)
            Assert.Equal(AiRequestGate.CooldownMessage, (await Rejected(ApiErrorCodes.AiUnavailable, Request())).Message);

        Assert.Equal(0, _briefer.Calls);
        _gate.ReportSuccess();
        Assert.True((await For(1).Ask(Request())).Success);
    }

    [Fact]
    public async Task 輸入不合規則或沒有這種問法_不占名額不備料()
    {
        var empty = Request();
        empty.Messages.Clear();
        await Rejected(ApiErrorCodes.ValidationFailed, empty);

        var unknown = Request();
        unknown.Page = "no-such-page";
        await Rejected(ApiErrorCodes.ValidationFailed, unknown);

        Assert.Equal(0, _briefer.Calls);
        Assert.Equal(0, _queue.ActiveCount);
    }

    [Fact]
    public async Task 滿了_不扣節流不備料()
    {
        var places = Enumerable.Range(11, 6).Select(n => _queue.Reserve(n)).ToList();
        for (var i = 0; i < 10; i++) await Rejected(ApiErrorCodes.AiQueueFull, Request());
        Assert.Equal(0, _briefer.Calls);

        places[0].Dispose();
        Assert.True((await For(1).Ask(Request())).Success);
    }

    [Fact]
    public async Task 超過每分鐘次數_不備料_名額歸還()
    {
        for (var i = 0; i < 6; i++) Assert.True(_throttle.TryAcquire(1, _clock.GetUtcNow().UtcDateTime));

        var controller = For(1);
        var rejected = await controller.Ask(Request());

        Assert.Equal(ApiErrorCodes.RateLimited, rejected.Error!.Code);
        Assert.Equal(429, controller.Response.StatusCode);
        Assert.Equal(0, _briefer.Calls);
        Assert.Equal(0, _queue.ActiveCount);
    }

    [Fact]
    public async Task 備料擲例外_名額歸還_本人可再問()
    {
        _briefer.Error = new InvalidOperationException("備料失敗");
        await Assert.ThrowsAsync<InvalidOperationException>(() => For(1).Ask(Request()));
        Assert.Equal(0, _queue.ActiveCount);

        _briefer.Error = null;
        Assert.True((await For(1).Ask(Request())).Success);
    }

    /// <summary>送出後立刻換頁：瀏覽器中斷送出的請求，但換頁後前端會拿同一個編號接著查</summary>
    [Fact]
    public async Task 備料途中瀏覽器斷線_照常備完並排入()
    {
        using var disconnected = new CancellationTokenSource();
        var controller = For(1);
        controller.HttpContext.RequestAborted = disconnected.Token;
        _briefer.Hold = new TaskCompletionSource();
        var request = Request();
        request.Id = "0123456789abcdef0123456789abcdef";

        var asking = controller.Ask(request);
        disconnected.Cancel();
        Assert.False(_briefer.Token.IsCancellationRequested);
        _briefer.Hold.SetResult();
        await asking;

        await Until(() => For(1).Get(request.Id).Data!.State == AiQuestionStates.Done);
    }

    [Fact]
    public async Task 備料途中本人取消_備料停下_名額歸還()
    {
        _briefer.Hold = new TaskCompletionSource();
        var request = Request();
        request.Id = "0123456789abcdef0123456789abcdef";

        var asking = For(1).Ask(request);
        Assert.True(For(1).Cancel(request.Id).Success);

        var ex = await Assert.ThrowsAsync<DomainException>(() => asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal((ApiErrorCodes.NotFound, AiQuestionQueue.MissingMessage), (ex.Code, ex.Message));
        Assert.Equal((0, 0), (_queue.ActiveCount, _ai.Calls));
    }

    [Fact]
    public async Task 依問法與頁面找備料_不限頁面的問法任何頁都可用()
    {
        var anyPage = new RecordingBriefer { Mode = AiQuestionModes.Manual, Page = null };
        var request = Request();
        request.Mode = AiQuestionModes.Manual;
        request.Page = "work-orders";

        await For(1, _briefer, anyPage).Ask(request);

        Assert.Equal((0, 1), (_briefer.Calls, anyPage.Calls));
    }

    // ── 對話規則 ──────────────────────────────────────────────

    [Fact]
    public void 對話規則_十輪可以_第十一輪不行()
    {
        AiConversationRules.Validate(Turns(10));
        Assert.Contains("10 輪上限", Assert.Throws<DomainException>(() => AiConversationRules.Validate(Turns(11))).Message);
    }

    [Theory]
    [InlineData("assistant")]
    [InlineData("user,assistant")]
    [InlineData("user,user,user")]
    [InlineData("assistant,user")]
    [InlineData("system,user")]
    public void 對話規則_角色必須交錯且最後是使用者(string roles)
    {
        var messages = roles.Split(',').Select(r => new ChatMessageDto { Role = r, Content = "x" }).ToList();
        Assert.Equal(ApiErrorCodes.ValidationFailed, Assert.Throws<DomainException>(() => AiConversationRules.Validate(messages)).Code);
    }

    [Fact]
    public void 對話規則_長度上限_使用者500_AI1500()
    {
        List<ChatMessageDto> Of(int user, int ai) => new()
        {
            new() { Role = "user", Content = "問" },
            new() { Role = "assistant", Content = new string('答', ai) },
            new() { Role = "user", Content = new string('問', user) }
        };
        AiConversationRules.Validate(Of(500, 1500));
        Assert.Throws<DomainException>(() => AiConversationRules.Validate(Of(501, 1500)));
        Assert.Throws<DomainException>(() => AiConversationRules.Validate(Of(500, 1501)));
        Assert.Throws<DomainException>(() => AiConversationRules.Validate(Of(0, 1)));
    }

    [Fact]
    public void 對話規則_陣列裡有空項目是輸入錯誤_不是系統錯誤() =>
        Assert.Equal(ApiErrorCodes.ValidationFailed,
            Assert.Throws<DomainException>(() => AiConversationRules.Validate(new List<ChatMessageDto> { null! })).Code);

    // ── 工具 ──────────────────────────────────────────────

    private static List<ChatMessageDto> Turns(int userTurns) => Enumerable.Range(0, userTurns * 2 - 1)
        .Select(i => new ChatMessageDto { Role = i % 2 == 0 ? "user" : "assistant", Content = "x" }).ToList();

    private static AskAiRequest Request() => new()
    {
        Mode = AiQuestionModes.Page, Page = "test-page",
        Messages = new() { new ChatMessageDto { Role = "user", Content = "怎麼了" } }
    };

    private AiQuestionsController For(long userId, params IAiQuestionBriefer[] briefers) =>
        new(_ai, _gate, _queue, briefers.Length > 0 ? briefers : new[] { _briefer }, _throttle, FakeCurrentUser.ForUser(userId), _clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private async Task<DomainException> Rejected(string code, AskAiRequest request)
    {
        var ex = await Assert.ThrowsAsync<DomainException>(() => For(1).Ask(request));
        Assert.Equal(code, ex.Code);
        return ex;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 2000 && !done(); i++) await Task.Delay(5);
        Assert.True(done(), "等不到預期的狀態");
    }

    private sealed class RecordingBriefer : IAiQuestionBriefer
    {
        public string Mode { get; init; } = AiQuestionModes.Page;
        public string? Page { get; init; } = "test-page";
        public int Calls { get; private set; }
        public Exception? Error { get; set; }

        /// <summary>有值時備料停在這裡，直到放行或被取消</summary>
        public TaskCompletionSource? Hold { get; set; }
        public CancellationToken Token { get; private set; }

        public async Task<AiBrief> BriefAsync(AskAiRequest request, CancellationToken ct)
        {
            Calls++;
            Token = ct;
            if (Hold != null) await Hold.Task.WaitAsync(ct);
            if (Error != null) throw Error;
            return new AiBrief("system", "user", text => new AiAnswerDto { Text = text });
        }
    }
}
