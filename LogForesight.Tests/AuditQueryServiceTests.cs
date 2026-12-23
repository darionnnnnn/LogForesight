using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// docs/archive/FEEDBACK-8-PLAN.md #6：稽核紀錄「帳號」欄補上顯示名稱素材，讓前端能統一顯示
/// 「顯示名稱(帳號)」。登入失敗等情境常見帳號打錯／查無使用者，必須優雅退回、不出錯。
/// </summary>
public class AuditQueryServiceTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly AuditLogStore _store;
    private readonly FakeUserStore _users = new();
    private readonly AuditQueryService _service;

    public AuditQueryServiceTests()
    {
        _store = new AuditLogStore(_fixture.LogStore("audit"));
        _service = new AuditQueryService(_store, _users, new UserDisplayNameService(new FakeSystemSettingsStore()));
    }

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public void 查得到使用者時補上顯示名稱()
    {
        _users.Upsert(new WebUser { Account = "DOMAIN\\alice", DisplayName = "小美" });
        _store.Append(new AuditEntry { Action = "login", OccurredAt = DateTime.Now, Account = "DOMAIN\\alice" });

        var result = _service.Query(new AuditQuery { Page = 1, PageSize = 10 });

        var entry = Assert.Single(result.Items);
        Assert.Equal("小美", entry.AccountDisplayName);
    }

    /// <summary>登入失敗時帳號常打錯或根本不存在——查無使用者要退回 null，不能整筆出錯</summary>
    [Fact]
    public void 查無使用者時顯示名稱為null()
    {
        _store.Append(new AuditEntry { Action = "login_failed", OccurredAt = DateTime.Now, Account = "DOMAIN\\typo-user" });

        var result = _service.Query(new AuditQuery { Page = 1, PageSize = 10 });

        var entry = Assert.Single(result.Items);
        Assert.Null(entry.AccountDisplayName);
        Assert.Equal("DOMAIN\\typo-user", entry.Account);
    }

    /// <summary>
    /// 回饋二十輪作業 A：起訖顛倒時由 controller 的 ParseDateRange 自動交換。
    /// 這支刻意走 controller 而非直接呼叫 ParseDateRange——只測工具函式的話，
    /// controller 忘了接上也照樣全綠。
    /// </summary>
    [Fact]
    public void Controller查詢_起訖顛倒_自動交換後查得到資料()
    {
        _store.Append(new AuditEntry
        {
            Action = "login",
            OccurredAt = DateTime.Today.AddDays(-3).AddHours(9),
            Account = "DOMAIN\\alice"
        });
        var controller = new LogForesight.Web.Controllers.Api.AuditController(_service);

        var 顛倒 = controller.Query(
            from: DateTime.Today.ToString("yyyy-MM-dd"),
            to: DateTime.Today.AddDays(-7).ToString("yyyy-MM-dd"),
            userId: null, actions: null, targetKind: null, result: null);

        Assert.Single(顛倒.Data!.Items);
    }

    /// <summary>
    /// 選了帳號就只有那個人的紀錄，包含密碼錯誤的登入失敗（當下還不知道是誰，列上沒有使用者編號、只有輸入的帳號）。
    /// </summary>
    [Fact]
    public void Controller選帳號_只有該帳號的紀錄_含密碼錯誤的登入失敗()
    {
        var alice = _users.Upsert(new WebUser { Account = "alice", DisplayName = "小美" });
        var bob = _users.Upsert(new WebUser { Account = "bob", DisplayName = "小明" });
        void Add(string action, string account, long? userId) =>
            _store.Append(new AuditEntry { Action = action, OccurredAt = DateTime.Today, Account = account, UserId = userId });
        Add("host_update", "alice", alice.UserId);
        Add("login_failed", "Alice", null);
        Add("login_failed", "CORP\\alice", null);
        Add("login_failed", "malice", null);
        Add("host_update", "bob", bob.UserId);
        Add("login_failed", "bob", null);
        var controller = new LogForesight.Web.Controllers.Api.AuditController(_service);

        List<string> Accounts(long? userId) => controller.Query(
            from: null, to: null, userId: userId, actions: null, targetKind: null, result: null)
            .Data!.Items.Select(i => i.Account).OrderBy(a => a, StringComparer.Ordinal).ToList();

        Assert.Equal(new[] { "Alice", "CORP\\alice", "alice" }, Accounts(alice.UserId));
        Assert.Equal(new[] { "bob", "bob" }, Accounts(bob.UserId));
        Assert.Empty(Accounts(9999));
        Assert.Equal(6, Accounts(null).Count);
    }

    [Fact]
    public void Controller_excludeActions參數排除指定動作()
    {
        _store.Append(new AuditEntry { Action = "login", OccurredAt = DateTime.Today, Account = "DOMAIN\\alice" });
        _store.Append(new AuditEntry { Action = "host_update", OccurredAt = DateTime.Today, Account = "DOMAIN\\alice" });
        var controller = new LogForesight.Web.Controllers.Api.AuditController(_service);

        var response = controller.Query(
            from: null, to: null, userId: null, actions: null, targetKind: null, result: null,
            excludeActions: "login,logout");

        Assert.Equal("host_update", Assert.Single(response.Data!.Items).Action);
    }

    /// <summary>
    /// 每個動作代碼都要有中文名稱：稽核頁的「動作」欄直接印對照表的值，漏登錄的代碼會以
    /// <c>prtg_backfill_run</c> 這種內部字串出現在畫面上。用反射掃常數，新增動作忘了登錄時這裡就紅。
    /// </summary>
    [Fact]
    public void 每個稽核動作代碼都有中文名稱()
    {
        var names = _service.GetActionNames();
        var codes = typeof(AuditActions)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name != nameof(AuditActions.SystemAccount))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(codes);
        var missing = codes.Where(c => !names.ContainsKey(c)).ToList();
        Assert.True(missing.Count == 0, "缺中文名稱的動作代碼：" + string.Join(", ", missing));
    }
}
