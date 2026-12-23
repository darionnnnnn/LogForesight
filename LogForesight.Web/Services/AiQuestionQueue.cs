using LogForesight.Core.Analysis;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using NLog;

namespace LogForesight.Web.Services;

/// <summary>
/// 詢問 AI 的佇列（Singleton）：名額、先後順序、進度、結果保管、取消。只拿組好的 <see cref="AiBrief"/>，不知道問的是什麼。
///
/// 一題的狀態：備料 → 排隊 → 執行 → 完成或失敗；取消、離線、過期就整題移除，之後查同一個編號查不到。
/// 所有狀態都在 <see cref="_lock"/> 內改變；AI 呼叫在鎖外執行，回來時題目已不在執行中就丟棄結果，
/// 所以完成與取消同時發生時只會有一個結果，名額也只還一次。
/// </summary>
public sealed class AiQuestionQueue : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>同時執行的題數；與閘道的名額相同，多了也只是在閘道前面等</summary>
    public const int MaxRunning = AiRequestGate.InteractiveLimit;
    public const int MaxWaiting = 4;

    /// <summary>多久沒來查進度就視為離開（關掉分頁、離線）</summary>
    public static readonly TimeSpan AbandonAfter = TimeSpan.FromSeconds(45);

    /// <summary>完成或失敗的結果保留多久</summary>
    public static readonly TimeSpan KeepResult = TimeSpan.FromMinutes(5);

    /// <summary>保留的結果數上限；超過時丟最舊的</summary>
    internal const int MaxKept = 200;

    public const string FullMessage = "現在問的人比較多，請稍後再試";
    public const string PendingMessage = "你還有一題在處理中，請等它回覆或先取消，再問下一題";
    public const string MissingMessage = "找不到這一題，可能已經過期或取消，請重新送出。";
    public const string FailedMessage = "AI 目前忙碌或無法回應，稍後再試。";

    private readonly IWebAiService _ai;
    private readonly IAiRequestGate _gate;
    private readonly TimeProvider _time;
    private readonly object _lock = new();

    /// <summary>所有還查得到的題目：進行中最多 6 題，加上保留中的結果</summary>
    private readonly Dictionary<(long UserId, string Id), Question> _questions = new();

    /// <summary>排隊中的題目，先到的在前</summary>
    private readonly List<Question> _waiting = new();

    // 自站台啟動累計的計數（健康頁）
    private int _asked;
    private int _queued;
    private int _rejectedFull;
    private int _failed;
    private int _within15Seconds;
    private int _within30Seconds;
    private int _over30Seconds;

    private ITimer? _timer;
    private bool _disposed;

    public AiQuestionQueue(IWebAiService ai, IAiRequestGate gate, TimeProvider time)
    {
        _ai = ai;
        _gate = gate;
        _time = time;
    }

    /// <summary>
    /// 先占一個名額再去備料：備料會查資料庫，滿了就不該做。沒有 <see cref="Place.Submit"/> 就 Dispose（備料失敗）會還名額。
    /// <paramref name="id"/> 由前端產生，占到名額就查得到進度、取消得掉——送出後立刻換頁也接得上；只在本人的題目裡比對，撞到別人的編號沒有影響。
    /// </summary>
    public Place Reserve(long userId, string? id = null)
    {
        lock (_lock)
        {
            SweepLocked();
            var active = _questions.Values.Where(q => q.IsActive).ToList();
            if (active.Any(q => q.UserId == userId))
                throw new DomainException(ApiErrorCodes.AiQuestionPending, PendingMessage);
            if (active.Count >= MaxRunning + MaxWaiting)
            {
                _rejectedFull++;
                throw new DomainException(ApiErrorCodes.AiQueueFull, FullMessage);
            }
            var question = new Question(string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id, userId, _time.GetUtcNow());
            // 同一個編號又送一次：舊的已經結束，以新的為準
            _questions[question.Key] = question;
            return new Place(this, question);
        }
    }

    /// <summary>查進度；同時代表提問的人還在。不是本人的、過期的、不存在的都回 null，不分辨。</summary>
    public AiQuestionDto? Get(long userId, string id)
    {
        lock (_lock)
        {
            SweepLocked();
            if (!TryFindLocked(userId, id, out var question)) return null;
            question.LastSeenAt = _time.GetUtcNow();
            return ToDtoLocked(question);
        }
    }

    /// <summary>取消（或丟掉已完成的結果）並立即讓出名額；找不到的情況同 <see cref="Get"/>，回 false。</summary>
    public bool Cancel(long userId, string id)
    {
        lock (_lock)
        {
            SweepLocked();
            if (!TryFindLocked(userId, id, out var question)) return false;
            RemoveLocked(question);
            StartNextLocked();
            ArmTimerLocked();
            return true;
        }
    }

    /// <summary>自站台啟動累計的計數（健康頁）</summary>
    public AiQuestionStatsDto GetStats()
    {
        lock (_lock)
        {
            return new AiQuestionStatsDto
            {
                Asked = _asked, Queued = _queued, RejectedFull = _rejectedFull, Failed = _failed,
                Within15Seconds = _within15Seconds, Within30Seconds = _within30Seconds, Over30Seconds = _over30Seconds
            };
        }
    }

    /// <summary>占著名額的題數：備料、排隊、執行中</summary>
    internal int ActiveCount
    {
        get { lock (_lock) return _questions.Values.Count(q => q.IsActive); }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            foreach (var question in _questions.Values.ToList()) RemoveLocked(question);
        }
    }

    private AiQuestionDto Submit(Question question, AiBrief brief)
    {
        lock (_lock)
        {
            // 備料途中站台關閉：題目已移除，不能再排進去
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 備料途中本人已取消：名額在當下就還了
            if (question.State != QuestionState.Preparing) throw DomainException.NotFound(MissingMessage);
            question.Brief = brief;
            question.State = QuestionState.Waiting;
            question.LastSeenAt = _time.GetUtcNow();
            _waiting.Add(question);
            _asked++;
            StartNextLocked();
            if (question.State == QuestionState.Waiting) _queued++;
            ArmTimerLocked();
            return ToDtoLocked(question);
        }
    }

    private void Release(Question question)
    {
        lock (_lock)
        {
            if (question.State == QuestionState.Preparing) RemoveLocked(question);
        }
    }

    private void StartNextLocked()
    {
        while (_waiting.Count > 0 && _questions.Values.Count(q => q.State == QuestionState.Running) < MaxRunning)
        {
            var next = _waiting[0];
            _waiting.RemoveAt(0);
            next.State = QuestionState.Running;
            var brief = next.Brief!;
            _ = Task.Run(() => RunAsync(next, brief));
        }
    }

    private async Task RunAsync(Question question, AiBrief brief)
    {
        AiAnswerDto? answer = null;
        try
        {
            var response = await _ai.AskAsync(brief.SystemPrompt, brief.UserPrompt, brief.Label, question.Cancellation.Token);
            if (response.Success && !string.IsNullOrWhiteSpace(response.Content))
            {
                answer = brief.ToAnswer(response.Content.Trim());
                answer.Truncated = response.Truncated;
            }
        }
        catch (OperationCanceledException) when (question.Cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warn(ex, "詢問 AI 的一題執行失敗（{Label}）", brief.Label);
        }
        Finish(question, answer);
    }

    private void Finish(Question question, AiAnswerDto? answer)
    {
        lock (_lock)
        {
            // 等待期間已取消或離線：名額在當下就還了，這份結果沒有人要
            if (question.State != QuestionState.Running) return;

            if (answer != null)
            {
                CompleteLocked(question, QuestionState.Done);
                question.Answer = answer;
                CountReplyLocked(question.FinishedAt - question.AskedAt);
            }
            else
            {
                var coolingDown = _gate.InteractiveCoolingDown;
                FailLocked(question, coolingDown ? AiRequestGate.CooldownMessage : FailedMessage);
                // AI 連不上：排隊的人現在就知道，不必輪到自己再各等一次逾時
                if (coolingDown)
                {
                    foreach (var waiting in _waiting) FailLocked(waiting, AiRequestGate.CooldownMessage);
                    _waiting.Clear();
                }
            }

            StartNextLocked();
            foreach (var oldest in _questions.Values.Where(q => q.IsFinished).OrderByDescending(q => q.FinishedAt).Skip(MaxKept).ToList())
                RemoveLocked(oldest);
            ArmTimerLocked();
        }
    }

    private void FailLocked(Question question, string message)
    {
        CompleteLocked(question, QuestionState.Failed);
        question.FailureText = message;
        _failed++;
    }

    private void CountReplyLocked(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.FromSeconds(15)) _within15Seconds++;
        else if (elapsed <= TimeSpan.FromSeconds(30)) _within30Seconds++;
        else _over30Seconds++;
    }

    private void CompleteLocked(Question question, QuestionState state)
    {
        question.State = state;
        question.FinishedAt = _time.GetUtcNow();
        question.Brief = null;   // 提示可能有數萬字，結果保留期間不必留著
    }

    private void RemoveLocked(Question question)
    {
        _questions.Remove(question.Key);
        _waiting.Remove(question);
        question.State = QuestionState.Removed;
        // 非同步取消：取消的後續動作不得在持鎖時就地執行
        _ = question.Cancellation.CancelAsync();
    }

    /// <summary>移除離線的題目與過期的結果，空出的名額讓給下一位</summary>
    private void SweepLocked()
    {
        var now = _time.GetUtcNow();
        var due = _questions.Values.Where(q => q.Deadline <= now).ToList();
        if (due.Count == 0) return;
        foreach (var question in due) RemoveLocked(question);
        StartNextLocked();
    }

    /// <summary>只在有題目時排一次性計時，到最早的期限才醒；沒有題目就停。</summary>
    private void ArmTimerLocked()
    {
        if (_disposed) return;
        var deadline = _questions.Values.Min(q => q.Deadline);
        if (deadline == null)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        _timer ??= _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var wait = deadline.Value - _time.GetUtcNow();
        // 計時器精度是毫秒：不足 1 毫秒的零頭進位，避免提早醒來空轉
        _timer.Change(wait > TimeSpan.FromMilliseconds(1) ? wait : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            if (_disposed) return;
            SweepLocked();
            ArmTimerLocked();
        }
    }

    private bool TryFindLocked(long userId, string id, out Question question) =>
        _questions.TryGetValue((userId, id), out question!);

    private AiQuestionDto ToDtoLocked(Question question) => new()
    {
        Id = question.Id,
        State = question.State switch
        {
            QuestionState.Waiting => AiQuestionStates.Queued,
            QuestionState.Preparing or QuestionState.Running => AiQuestionStates.Running,
            QuestionState.Done => AiQuestionStates.Done,
            _ => AiQuestionStates.Failed
        },
        Position = _waiting.IndexOf(question) + 1,
        Answer = question.Answer,
        Message = question.FailureText
    };

    /// <summary>占到的名額：備料成功後 <see cref="Submit"/>；備料失敗就由 Dispose 還回去。</summary>
    public sealed class Place : IDisposable
    {
        private readonly AiQuestionQueue _queue;
        private readonly Question _question;

        internal Place(AiQuestionQueue queue, Question question)
        {
            _queue = queue;
            _question = question;
        }

        /// <summary>
        /// 本人取消這一題（或站台關閉）時觸發。備料看這個、不看送出那個請求的連線：
        /// 送出後立刻換頁，連線會斷，但換頁後仍要接得上答案。
        /// </summary>
        public CancellationToken Cancelled => _question.Cancellation.Token;

        public AiQuestionDto Submit(AiBrief brief) => _queue.Submit(_question, brief);

        public void Dispose() => _queue.Release(_question);
    }

    internal enum QuestionState { Preparing, Waiting, Running, Done, Failed, Removed }

    internal sealed class Question(string id, long userId, DateTimeOffset askedAt)
    {
        public string Id { get; } = id;
        public long UserId { get; } = userId;
        public (long, string) Key => (UserId, Id);
        public DateTimeOffset AskedAt { get; } = askedAt;
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset FinishedAt { get; set; }
        public QuestionState State { get; set; } = QuestionState.Preparing;
        public AiBrief? Brief { get; set; }
        public AiAnswerDto? Answer { get; set; }
        public string? FailureText { get; set; }

        /// <summary>沒有計時與等待代碼，不需要釋放</summary>
        public CancellationTokenSource Cancellation { get; } = new();

        public bool IsActive => State is QuestionState.Preparing or QuestionState.Waiting or QuestionState.Running;
        public bool IsFinished => State is QuestionState.Done or QuestionState.Failed;

        /// <summary>到這一刻就移除；備料中由提問的請求自己負責，沒有期限</summary>
        public DateTimeOffset? Deadline => State switch
        {
            QuestionState.Waiting or QuestionState.Running => LastSeenAt + AbandonAfter,
            QuestionState.Done or QuestionState.Failed => FinishedAt + KeepResult,
            _ => null
        };
    }
}
