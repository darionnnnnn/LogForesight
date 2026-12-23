using System.Diagnostics;
using Xunit;

namespace LogForesight.Tests;

/// <summary><see cref="IRiskyEventStore"/> 的合約測試（docs/archive/WEB-SCHEDULER-PLAN.md §2）。</summary>
public class RiskyEventStoreContractTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();

    private IRiskyEventStore CreateStore() => new EfRiskyEventStore(_fx.NewContext);

    public void Dispose()
    {
        _fx.Dispose();
        GC.SuppressFinalize(this);
    }

    private static readonly DateTime Date = new(2026, 7, 31);

    private static RiskyEvent Event(long hostId, DateTime date, string source, int eventId, string message, DateTime? eventTime = null) => new()
    {
        HostId = hostId,
        Date = date.Date,
        LogName = "System",
        Source = source,
        EventId = eventId,
        EntryType = LogEntryType.Error,
        EventTime = eventTime ?? date,
        Message = message,
        RuleId = "builtin-disk-error",
        CreatedAt = DateTime.Now
    };

    [Fact]
    public void ReplaceDay寫入後Query可查回()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "msg-1") });

        var result = store.Query(1, Date, "disk", 153, null, maxResults: 20);

        Assert.Single(result);
        Assert.Equal("msg-1", result[0].Message);
    }

    [Fact]
    public void Query依事件時間新到舊排序()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent>
        {
            Event(1, Date, "disk", 153, "old", eventTime: Date.AddHours(1)),
            Event(1, Date, "disk", 153, "new", eventTime: Date.AddHours(5)),
            Event(1, Date, "disk", 153, "mid", eventTime: Date.AddHours(3))
        });

        var result = store.Query(1, Date, "disk", 153, null, maxResults: 20);

        Assert.Equal(new[] { "new", "mid", "old" }, result.Select(e => e.Message));
    }

    [Fact]
    public void Query受maxResults限制()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, Enumerable.Range(0, 10)
            .Select(i => Event(1, Date, "disk", 153, $"msg-{i}", eventTime: Date.AddMinutes(i)))
            .ToList());

        var result = store.Query(1, Date, "disk", 153, null, maxResults: 3);

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Query不比對其他主機日期或簽章()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "match") });

        Assert.Empty(store.Query(2, Date, "disk", 153, null, 20));              // 不同主機
        Assert.Empty(store.Query(1, Date.AddDays(1), "disk", 153, null, 20));   // 不同日期
        Assert.Empty(store.Query(1, Date, "disk", 999, null, 20));              // 不同 EventId
        Assert.Empty(store.Query(1, Date, "storahci", 153, null, 20));          // 不同 Source
    }

    [Fact]
    public void Query的Source比對不分大小寫()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "Storahci", 129, "match") });

        Assert.Single(store.Query(1, Date, "STORAHCI", 129, null, 20));
    }

    /// <summary>Linux 事件的 EventId 恆 0：同一支程式的登入失敗與登入成功只差在命中的規則，不能互相混進去</summary>
    [Fact]
    public void Query_同一支Linux程式_只回指定規則的事件()
    {
        RiskyEvent Sshd(string? ruleId, string message, int minute)
        {
            var e = Event(1, Date, "sshd", 0, message, eventTime: Date.AddMinutes(minute));
            e.LogName = "Linux";
            e.RuleId = ruleId;
            return e;
        }
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent>
        {
            Sshd("ssh-bruteforce", "Failed password", 1), Sshd("ssh-accept", "Accepted password", 2),
            Sshd("ssh-accept", "Accepted publickey", 3), Sshd(null, "Connection closed", 4)
        });

        Assert.Equal(new[] { "Failed password" }, store.Query(1, Date, "sshd", 0, "ssh-bruteforce", 20).Select(e => e.Message));
        Assert.Equal(new[] { "Accepted publickey" }, store.Query(1, Date, "sshd", 0, "ssh-accept", 1).Select(e => e.Message));
        Assert.Equal(new[] { "Connection closed" }, store.Query(1, Date, "sshd", 0, null, 20).Select(e => e.Message));
    }

    /// <summary>有 EventId 的事件，來源加 EventId 就是一個問題；規則後來換了也不能因此查不到</summary>
    [Fact]
    public void Query_EventId不是0_不看規則()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "match") });

        Assert.Single(store.Query(1, Date, "disk", 153, "another-rule", 20));
    }

    [Fact]
    public void ReplaceDay重寫同一天會清除舊列不殘留()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "first-run") });
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "second-run") });

        var result = store.Query(1, Date, "disk", 153, null, 20);

        Assert.Single(result);
        Assert.Equal("second-run", result[0].Message);
    }

    [Fact]
    public void ReplaceDay不影響其他主機或其他日期的既有資料()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "host1") });
        store.ReplaceDay(2, Date, new List<RiskyEvent> { Event(2, Date, "disk", 153, "host2") });
        store.ReplaceDay(1, Date.AddDays(1), new List<RiskyEvent> { Event(1, Date.AddDays(1), "disk", 153, "tomorrow") });

        store.ReplaceDay(1, Date, new List<RiskyEvent>()); // 覆寫成空清單

        Assert.Empty(store.Query(1, Date, "disk", 153, null, 20));
        Assert.Single(store.Query(2, Date, "disk", 153, null, 20));
        Assert.Single(store.Query(1, Date.AddDays(1), "disk", 153, null, 20));
    }

    // ── QueryDay（回饋十三輪 C：孤兒補跑產報告，一次取整日暫存）───────────────────

    [Fact]
    public void QueryDay取回整天所有簽章不分Source或EventId()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent>
        {
            Event(1, Date, "disk", 153, "disk-msg", eventTime: Date.AddHours(1)),
            Event(1, Date, "Ntfs", 55, "ntfs-msg", eventTime: Date.AddHours(2))
        });

        var result = store.QueryDay(1, Date);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, e => e.Message == "disk-msg");
        Assert.Contains(result, e => e.Message == "ntfs-msg");
    }

    [Fact]
    public void QueryDay依事件時間新到舊排序()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent>
        {
            Event(1, Date, "disk", 153, "old", eventTime: Date.AddHours(1)),
            Event(1, Date, "Ntfs", 55, "new", eventTime: Date.AddHours(5))
        });

        var result = store.QueryDay(1, Date);

        Assert.Equal(new[] { "new", "old" }, result.Select(e => e.Message));
    }

    [Fact]
    public void QueryDay不比對其他主機或其他日期()
    {
        var store = CreateStore();
        store.ReplaceDay(1, Date, new List<RiskyEvent> { Event(1, Date, "disk", 153, "match") });

        Assert.Empty(store.QueryDay(2, Date));              // 不同主機
        Assert.Empty(store.QueryDay(1, Date.AddDays(1)));   // 不同日期
    }

    [Fact]
    public void QueryDay查無資料時回空清單()
    {
        var store = CreateStore();

        Assert.Empty(store.QueryDay(1, Date));
    }

    [Fact]
    public void Prune清除超過保留天數的紀錄()
    {
        var store = CreateStore();
        var old = DateTime.Today.AddDays(-20);
        var recent = DateTime.Today.AddDays(-5);
        store.ReplaceDay(1, old, new List<RiskyEvent> { Event(1, old, "disk", 153, "old") });
        store.ReplaceDay(1, recent, new List<RiskyEvent> { Event(1, recent, "disk", 153, "recent") });

        var pruned = store.Prune(retentionDays: 14);

        Assert.Equal(1, pruned);
        Assert.Empty(store.Query(1, old, "disk", 153, null, 20));
        Assert.Single(store.Query(1, recent, "disk", 153, null, 20));
    }

    [Fact]
    public void Prune無過期紀錄時回傳0()
    {
        var store = CreateStore();
        store.ReplaceDay(1, DateTime.Today, new List<RiskyEvent> { Event(1, DateTime.Today, "disk", 153, "today") });

        Assert.Equal(0, store.Prune(retentionDays: 14));
    }

    [Fact]
    public void Prune超過單次上限分批清除_第一次清maxRows筆_第二次清餘下5筆()
    {
        var store = new EfRiskyEventStore(_fx.NewContext);
        var old = DateTime.Today.AddDays(-20);
        const int maxRows = 20;
        var events = Enumerable.Range(0, maxRows + 5)
            .Select(i => Event(1, old, "disk", 153, "old-" + i)).ToList();
        store.ReplaceDay(1, old, events);

        Assert.Equal(maxRows, store.Prune(14, maxRows, 7));
        Assert.Equal(5, store.Prune(14, maxRows, 7));
        Assert.Equal(0, store.Prune(14, maxRows, 7));
    }
}
