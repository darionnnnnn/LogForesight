using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// docs/archive/HISTORY.md #7：一次新增多個帳號。UserAdminService 先前沒有專屬測試檔，
/// 這裡順帶補上既有 SaveUser／SetUserGroups 的基本案例，再測批次新增。
/// </summary>
public class UserAdminServiceTests
{
    private readonly FakeUserStore _users = new();
    private readonly FakeUserGroupStore _groups = new();
    private readonly FakeHostStore _hosts = new();
    private readonly FakeHostGroupStore _hostGroups = new();
    private readonly FakeGroupAccessStore _access = new();
    private readonly FakeIssueCaseStore _cases = new();
    private readonly RecordingAuditService _audit = new();
    private readonly FakeSystemSettingsStore _settings = new();
    private readonly FakeHandlingStore _history = new();

    /// <summary>
    /// 使用者詳細（§3）要回答「這個人看得到什麼」，因此刻意串**真實的**
    /// <see cref="VisibilityService"/>——用放行一切的替身會讓群組授權／負責人兩條路徑
    /// 的區分（ViaGroup／ViaOwner 徽章）測不出來。檢視者身分只需具備 Maintain。
    /// </summary>
    private UserAdminService Create() => new(
        _users, _groups, _hosts, _hostGroups, _cases,
        new VisibilityService(
            FakeCurrentUser.WithCapabilities(LogForesight.Web.Auth.Capability.Maintain),
            _users, _groups, _access, _hosts, _cases, _settings),
        _audit,
        new LogForesight.Web.Auth.UserCapabilityResolver(_groups, _hosts),
        new UserDisplayNameService(_settings), TestPermissionStamps.Shared, _history, _settings);

    private UserAdminService CreateWith(IWorkOrderStore orders) => new(
        _users, _groups, _hosts, _hostGroups, _cases,
        new VisibilityService(
            FakeCurrentUser.WithCapabilities(LogForesight.Web.Auth.Capability.Maintain),
            _users, _groups, _access, _hosts, _cases, _settings),
        _audit,
        new LogForesight.Web.Auth.UserCapabilityResolver(_groups, _hosts),
        new UserDisplayNameService(_settings), TestPermissionStamps.Shared, _history, _settings, orders);

    private static WorkOrder OrderOf(long handlerId, string source, int eventId, DateTime? closed = null) => new()
    {
        SourceName = source, EventId = eventId, IssueLabel = $"{source} {eventId}", HandlerId = handlerId,
        Origin = WorkOrderOrigins.Manual, ScopeKind = WorkOrderScopes.Hosts, CreatedByAccount = "admin",
        CreatedAt = DateTime.Today.AddHours(-1), ClosedAt = closed
    };

    /// <summary>編輯既有使用者要帶開啟編輯時讀到的版本（第 81 輪批次 M）；測試以目前資料的版本代表「剛開啟編輯」</summary>
    private string VersionOf(string account) => UserVersion.Of(_users.FindByAccount(account)!);

    [Fact]
    public void 停用帳號_回應帶進行中單數_已結案不算_0張時為0()
    {
        var orders = new FakeWorkOrderStore(_cases);
        var user = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "處理人", Active = true });
        var service = CreateWith(orders);

        // 沒有任何單：回 0，畫面不提示
        Assert.Equal(0, service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\h", DisplayName = "處理人", Active = false, Version = VersionOf("DOMAIN\\h") }).ActiveWorkOrders);

        orders.Insert(OrderOf(user.UserId, "disk", 1));
        orders.Insert(OrderOf(user.UserId, "disk", 2));
        orders.Insert(OrderOf(user.UserId, "disk", 3, closed: DateTime.Now));
        orders.Insert(OrderOf(user.UserId + 1, "disk", 4));

        var saved = service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\h", DisplayName = "處理人", Active = false, Version = VersionOf("DOMAIN\\h") });

        Assert.False(saved.Active);
        Assert.Equal(2, saved.ActiveWorkOrders);
    }

    [Fact]
    public void 暫停接單_回傳進行中單數_恢復時同樣回傳()
    {
        var orders = new FakeWorkOrderStore(_cases);
        var user = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "處理人", Active = true });
        var service = CreateWith(orders);
        Assert.Equal(0, service.SetDispatchPaused(user.UserId, true));

        orders.Insert(OrderOf(user.UserId, "disk", 1));

        Assert.Equal(1, service.SetDispatchPaused(user.UserId, true));
        Assert.True(_users.Get(user.UserId)!.DispatchPaused);
        Assert.Equal(1, service.SetDispatchPaused(user.UserId, false));
    }

    [Fact]
    public void 改派歷程只認明確原處理人_不受案件最近掛接日移動影響()
    {
        var user = SetupVisibilityFixture();
        var next = _users.Upsert(new WebUser { Account = "next", DisplayName = "新處理人", Active = true });
        _settings.Update(s => s.AuditRetentionDays = 30);
        foreach (var entry in new[]
        {
            new RecordHandlingLog { CaseId = "mine", PreviousHandlerId = user.UserId, HandlerId = next.UserId, CreatedAt = DateTime.Now.AddDays(-2) },
            new RecordHandlingLog { CaseId = "other", PreviousHandlerId = next.UserId, HandlerId = user.UserId, CreatedAt = DateTime.Now.AddDays(-1) },
            new RecordHandlingLog { CaseId = "unknown", Note = "移入單號 123", CreatedAt = DateTime.Now },
            new RecordHandlingLog { CaseId = "expired", PreviousHandlerId = user.UserId, HandlerId = next.UserId, CreatedAt = DateTime.Now.AddDays(-40) }
        })
        {
            entry.HostName = "SRV-A";
            entry.Date = DateTime.Today.AddDays(-10);
            entry.Action = HandlingActions.CaseReassign;
            _history.AppendLog(entry);
        }
        var row = Assert.Single(Create().GetUserDetail(user.UserId).AssignmentHistory);
        Assert.Equal("mine", row.CaseId);
        Assert.Equal("reassigned", row.Status);
        Assert.Equal("新處理人", row.NewHandler);
    }

    /// <summary>C2：使用者 Email 儲存時必須是單一合法位址；含逗號、分號、顯示名稱或格式錯誤一律拒絕，且不建立使用者</summary>
    [Theory]
    [InlineData("a@corp.local,b@corp.local")]
    [InlineData("a@corp.local;b@corp.local")]
    [InlineData("王小明 <a@corp.local>")]
    [InlineData("not-an-email")]
    public void SaveUser_Email不是單一合法位址_被拒且不建立使用者(string email)
    {
        var service = Create();

        var ex = Assert.Throws<DomainException>(() =>
            service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\mail", DisplayName = "信箱測試", Email = email }));

        Assert.Contains("Email", ex.Message);
        Assert.Null(_users.FindByAccount("DOMAIN\\mail"));
    }

    /// <summary>升級前存下的多位址信箱：信箱沒改時停用、改名照常存得進去；改成另一個不合格值仍被拒；寄信端另由 EligibleEmail 擋掉</summary>
    [Fact]
    public void SaveUser_既有多位址信箱未變動_可停用與改名_改動才驗證()
    {
        const string legacy = "a@corp.local,b@corp.local";
        _users.Upsert(new WebUser { Account = "DOMAIN\\legacy", DisplayName = "舊", Email = legacy, Active = true });
        var service = Create();

        var saved = service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\legacy", DisplayName = "新名", Email = legacy, Active = false, Version = VersionOf("DOMAIN\\legacy") });
        Assert.False(saved.Active);
        Assert.Equal("新名", _users.FindByAccount("DOMAIN\\legacy")!.DisplayName);
        Assert.Equal(legacy, _users.FindByAccount("DOMAIN\\legacy")!.Email);

        // 改成另一個不合格值：驗證照舊
        Assert.Throws<DomainException>(() =>
            service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\legacy", DisplayName = "新名", Email = "x@corp.local;y@corp.local" }));
        // 改成單一合法位址：通過
        Assert.Equal("ok@corp.local", service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\legacy", DisplayName = "新名", Email = "ok@corp.local", Version = VersionOf("DOMAIN\\legacy") }).Email);
    }

    [Fact]
    public void SaveUser_單一合法Email_通過並存下修剪後的值()
    {
        var saved = Create().SaveUser(new SaveUserRequest { Account = "DOMAIN\\mail", DisplayName = "信箱測試", Email = "  a@corp.local " });

        Assert.Equal("a@corp.local", saved.Email);
        Assert.Equal("a@corp.local", _users.FindByAccount("DOMAIN\\mail")!.Email);
    }

    private long AddGroup(string name) => _groups.Upsert(new UserGroup { GroupName = name, Role = UserRole.User, Active = true }).GroupId;

    [Fact]
    public void BatchCreateUsers_全新帳號_逐一建立並套用群組()
    {
        var groupId = AddGroup("部門A");
        var service = Create();

        var result = service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "DOMAIN\\a", "DOMAIN\\b" },
            GroupIds = new List<long> { groupId }
        });

        Assert.Equal(new[] { "DOMAIN\\a", "DOMAIN\\b" }, result.Created);
        Assert.Empty(result.Overwritten);
        Assert.Empty(result.Skipped);

        var created = _users.FindByAccount("DOMAIN\\a");
        Assert.NotNull(created);
        Assert.Equal("DOMAIN\\a", created!.DisplayName);   // 顯示名稱預設＝帳號
        Assert.Null(created.Email);
        Assert.Contains(groupId, created.GroupIds);
    }

    [Fact]
    public void BatchCreateUsers_帳號去除空白與重複()
    {
        var service = Create();

        var result = service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "  DOMAIN\\a  ", "", "  ", "DOMAIN\\a", "DOMAIN\\A" }
        });

        Assert.Single(result.Created);   // 不分大小寫去重，三種寫法只算一筆
        Assert.Equal("DOMAIN\\a", result.Created[0]);
    }

    [Fact]
    public void 新增使用者撞到已存在的帳號_驗證錯誤_不是版本衝突()
    {
        var service = Create();
        service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\dup", DisplayName = "原本的名字" });

        var ex = Assert.Throws<DomainException>(() =>
            service.SaveUser(new SaveUserRequest { Account = "domain\\DUP", DisplayName = "新名字", IsNew = true }));

        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
        Assert.Contains("已存在", ex.Message);
        Assert.Equal("原本的名字", _users.FindByAccount("DOMAIN\\dup")!.DisplayName);
    }

    [Fact]
    public void 編輯既有使用者帶舊版本_仍是409版本衝突()
    {
        var service = Create();
        service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\edit", DisplayName = "甲" });
        var stale = VersionOf("DOMAIN\\edit");
        service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\edit", DisplayName = "乙", Version = stale });

        var ex = Assert.Throws<ConcurrentUpdateException>(() =>
            service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\edit", DisplayName = "丙", Version = stale }));

        Assert.NotNull(ex);
        Assert.Equal("乙", _users.FindByAccount("DOMAIN\\edit")!.DisplayName);
    }

    [Fact]
    public void BatchCreateUsers_已存在帳號_預設跳過不動()
    {
        var groupA = AddGroup("A");
        var groupB = AddGroup("B");
        var service = Create();
        service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\existing", DisplayName = "原本的名字" });
        service.SetUserGroups(_users.FindByAccount("DOMAIN\\existing")!.UserId, new[] { groupA });

        var result = service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "DOMAIN\\existing" },
            GroupIds = new List<long> { groupB },
            OverwriteExisting = false
        });

        Assert.Empty(result.Created);
        Assert.Empty(result.Overwritten);
        Assert.Equal(new[] { "DOMAIN\\existing" }, result.Skipped);

        var user = _users.FindByAccount("DOMAIN\\existing")!;
        Assert.Equal("原本的名字", user.DisplayName);   // 完全沒被動過
        Assert.Contains(groupA, user.GroupIds);
        Assert.DoesNotContain(groupB, user.GroupIds);
    }

    [Fact]
    public void BatchCreateUsers_已存在帳號_OverwriteExisting時整組取代群組()
    {
        var groupA = AddGroup("A");
        var groupB = AddGroup("B");
        var service = Create();
        service.SaveUser(new SaveUserRequest { Account = "DOMAIN\\existing", DisplayName = "原本的名字" });
        service.SetUserGroups(_users.FindByAccount("DOMAIN\\existing")!.UserId, new[] { groupA });

        var result = service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "DOMAIN\\existing" },
            GroupIds = new List<long> { groupB },
            OverwriteExisting = true
        });

        Assert.Equal(new[] { "DOMAIN\\existing" }, result.Overwritten);

        var user = _users.FindByAccount("DOMAIN\\existing")!;
        Assert.Equal("原本的名字", user.DisplayName);   // 覆蓋只動群組，顯示名稱／Email 不動
        Assert.DoesNotContain(groupA, user.GroupIds);
        Assert.Contains(groupB, user.GroupIds);
    }

    [Fact]
    public void BatchCreateUsers_指定不存在的群組_丟例外()
    {
        var service = Create();

        Assert.Throws<DomainException>(() => service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "DOMAIN\\a" },
            GroupIds = new List<long> { 9999 }
        }));
    }

    [Fact]
    public void BatchCreateUsers_全空白帳號_丟例外()
    {
        var service = Create();

        Assert.Throws<DomainException>(() => service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "", "   " }
        }));
    }

    [Fact]
    public void BatchCreateUsers_超過上限_丟例外()
    {
        var service = Create();
        var accounts = Enumerable.Range(1, UserAdminService.BatchCreateMaxAccounts + 1)
            .Select(i => $"DOMAIN\\user{i}").ToList();

        Assert.Throws<DomainException>(() => service.BatchCreateUsers(new BatchCreateUsersRequest { Accounts = accounts }));
    }

    [Fact]
    public void BatchCreateUsers_每個新建帳號各一筆UserCreate稽核外加一筆批次摘要()
    {
        var service = Create();

        service.BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new List<string> { "DOMAIN\\a", "DOMAIN\\b" }
        });

        var userCreateEntries = _audit.Entries.Count(e => e.Action == AuditActions.UserCreate && e.TargetKind == "user");
        var batchSummaryEntries = _audit.Entries.Count(e => e.TargetKind == "user_batch");

        Assert.Equal(2, userCreateEntries);
        Assert.Equal(1, batchSummaryEntries);
    }

    // ── 使用者詳細（docs/archive/FEEDBACK-11-PLAN.md §3）──────────────────────────────

    /// <summary>建立「群組授權看得到 A、負責人看得到 B、兩者皆非的 C」三台主機</summary>
    private WebUser SetupVisibilityFixture()
    {
        var deptGroup = AddGroup("OO部門");
        var user = _users.Upsert(new WebUser
        {
            Account = "DOMAIN\\wang", DisplayName = "王小明", GroupIds = new List<long> { deptGroup }
        });

        var hostGroup = _hostGroups.Upsert(new HostGroup { GroupName = "OO部門主機" });
        _hosts.Upsert(new WebHost { HostName = "SRV-A", GroupIds = new List<long> { hostGroup.GroupId } });
        _hosts.Upsert(new WebHost { HostName = "SRV-B", OwnerUserIds = new List<long> { user.UserId } });
        _hosts.Upsert(new WebHost { HostName = "SRV-C" });

        _access.ReplaceAll(new[] { new GroupAccess { UserGroupId = deptGroup, HostGroupId = hostGroup.GroupId } });
        return user;
    }

    [Fact]
    public void GetUserDetail_可見主機含兩條路徑且標示來源()
    {
        var user = SetupVisibilityFixture();

        var service = Create();
        var hosts = service.GetVisibleHosts(user.UserId, 1, 50).Items;

        Assert.Equal(new[] { "SRV-A", "SRV-B" }, hosts.Select(h => h.HostName));
        Assert.Equal(2, service.GetUserDetail(user.UserId).VisibleHostCount);

        var viaGroup = hosts.Single(h => h.HostName == "SRV-A");
        Assert.True(viaGroup.ViaGroup);
        Assert.False(viaGroup.ViaOwner);

        var viaOwner = hosts.Single(h => h.HostName == "SRV-B");
        Assert.True(viaOwner.ViaOwner);
        Assert.False(viaOwner.ViaGroup);
    }

    /// <summary>可見主機分頁（第 77 輪 F-2）：總數正確、第二頁接續第一頁、詳情回應不再帶清單</summary>
    [Fact]
    public void 可見主機分頁_總數與接續_詳情只帶總數()
    {
        var user = SetupVisibilityFixture();
        var hostGroup = _hostGroups.GetAll().Single();
        for (var i = 0; i < 5; i++)
            _hosts.Upsert(new WebHost { HostName = $"SRV-Z{i}", GroupIds = new List<long> { hostGroup.GroupId } });
        var service = Create();

        var page1 = service.GetVisibleHosts(user.UserId, 1, 3);
        var page2 = service.GetVisibleHosts(user.UserId, 2, 3);
        var page3 = service.GetVisibleHosts(user.UserId, 3, 3);

        Assert.Equal(7, page1.Total);
        Assert.Equal(3, page1.Items.Count);
        var all = page1.Items.Concat(page2.Items).Concat(page3.Items).Select(h => h.HostName).ToList();
        Assert.Equal(7, all.Distinct().Count());
        Assert.Equal(all.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), all);
        Assert.Equal(7, service.GetUserDetail(user.UserId).VisibleHostCount);
        Assert.Null(typeof(UserDetailDto).GetProperty("VisibleHosts"));
    }

    /// <summary>兩條路徑可同時成立時兩顆徽章都要亮——拿掉負責人身分是否仍看得到，靠這個判斷</summary>
    [Fact]
    public void GetUserDetail_同時是負責人與群組授權_兩個來源都標示()
    {
        var user = SetupVisibilityFixture();
        var srvA = _hosts.FindByName("SRV-A")!;
        srvA.OwnerUserIds = new List<long> { user.UserId };
        _hosts.Upsert(srvA);

        var host = Create().GetVisibleHosts(user.UserId, 1, 50).Items.Single(h => h.HostName == "SRV-A");

        Assert.True(host.ViaGroup);
        Assert.True(host.ViaOwner);
    }

    /// <summary>能力要含負責人隱含的 Handle（§2b），否則畫面會說「這人沒有任何能力」卻能標處理狀態</summary>
    [Fact]
    public void GetUserDetail_負責人的能力含Handle()
    {
        var user = SetupVisibilityFixture();

        var detail = Create().GetUserDetail(user.UserId);

        Assert.Contains("處理（標記狀態、回覆交辦）", detail.Capabilities);
    }

    [Fact]
    public void GetUserDetail_被指派歷程以案件為來源_含已結案()
    {
        var user = SetupVisibilityFixture();
        _cases.Save(new IssueCase
        {
            CaseId = "c1", HostName = "SRV-B", IssueKey = "App|disk|153|1", IssueLabel = "disk 153",
            HandlerId = user.UserId, Status = IssueHandlingStatuses.InProgress,
            CreatedAt = new DateTime(2026, 8, 1), CreatedByAccount = "DOMAIN\\admin",
            FirstLinkedDate = new DateTime(2026, 7, 28), LastLinkedDate = new DateTime(2026, 8, 1)
        });
        _cases.Save(new IssueCase
        {
            CaseId = "c2", HostName = "SRV-B", IssueKey = "App|disk|7|1", IssueLabel = "disk 7",
            HandlerId = user.UserId, Status = IssueHandlingStatuses.Resolved,
            CreatedAt = new DateTime(2026, 7, 20), CreatedByAccount = "DOMAIN\\admin",
            ClosedAt = new DateTime(2026, 7, 25),
            FirstLinkedDate = new DateTime(2026, 7, 18), LastLinkedDate = new DateTime(2026, 7, 24)
        });

        var history = Create().GetUserDetail(user.UserId).AssignmentHistory;

        Assert.Equal(new[] { "c1", "c2" }, history.Select(h => h.CaseId));   // 新到舊
        Assert.False(history[0].Closed);
        Assert.True(history[1].Closed);
        Assert.Equal("DOMAIN\\admin", history[0].CreatedByAccount);
        // 主機名稱要能解析回 hostId，前端才連得到風險日詳情
        Assert.Equal(_hosts.FindByName("SRV-B")!.HostId, history[0].HostId);
    }

    /// <summary>
    /// 被指派歷程要帶案件所屬交辦單（回饋第 47 輪 D-2c），前端才組得出「所屬交辦單」欄的單號連結；
    /// 尚未整併的舊案件沒有單，維持 null（畫面顯示破折號）。
    /// </summary>
    [Fact]
    public void GetUserDetail_被指派歷程帶交辦單號_舊案件為null()
    {
        var user = SetupVisibilityFixture();
        _cases.Save(new IssueCase
        {
            CaseId = "c1", HostName = "SRV-B", IssueKey = "App|disk|153|1", IssueLabel = "disk 153",
            HandlerId = user.UserId, Status = IssueHandlingStatuses.InProgress, WorkOrderId = 88,
            CreatedAt = new DateTime(2026, 8, 1), CreatedByAccount = "DOMAIN\\admin",
            FirstLinkedDate = new DateTime(2026, 7, 28), LastLinkedDate = new DateTime(2026, 8, 1)
        });
        _cases.Save(new IssueCase
        {
            CaseId = "c2", HostName = "SRV-B", IssueKey = "App|disk|7|1", IssueLabel = "disk 7",
            HandlerId = user.UserId, Status = IssueHandlingStatuses.InProgress,
            CreatedAt = new DateTime(2026, 7, 20), CreatedByAccount = "DOMAIN\\admin",
            FirstLinkedDate = new DateTime(2026, 7, 18), LastLinkedDate = new DateTime(2026, 7, 24)
        });

        var history = Create().GetUserDetail(user.UserId).AssignmentHistory;

        Assert.Equal(88, history.Single(h => h.CaseId == "c1").WorkOrderId);
        Assert.Null(history.Single(h => h.CaseId == "c2").WorkOrderId);
    }

    [Fact]
    public void GetUserDetail_查無此人_回404()
    {
        var ex = Assert.Throws<DomainException>(() => Create().GetUserDetail(9999));

        Assert.Equal(ApiErrorCodes.NotFound, ex.Code);
    }

    /// <summary>停用帳號：可見範圍為空（停用優先於一切授權路徑），但歷程仍在（歷史事實）</summary>
    [Fact]
    public void GetUserDetail_已停用的使用者_可見主機為空但歷程保留()
    {
        var user = SetupVisibilityFixture();
        _cases.Save(new IssueCase
        {
            CaseId = "c1", HostName = "SRV-B", IssueKey = "App|disk|153|1", IssueLabel = "disk 153",
            HandlerId = user.UserId, Status = IssueHandlingStatuses.InProgress,
            CreatedAt = DateTime.Now, CreatedByAccount = "DOMAIN\\admin"
        });
        user.Active = false;
        _users.Upsert(user);

        var detail = Create().GetUserDetail(user.UserId);

        Assert.Equal(0, detail.VisibleHostCount);
        Assert.Empty(Create().GetVisibleHosts(user.UserId, 1, 50).Items);
        Assert.Empty(detail.Capabilities);
        Assert.Single(detail.AssignmentHistory);
    }

    /// <summary>
    /// 體檢 H3：清單頁必須看得見「負責人」這條授權路徑。
    /// 回饋第十一輪 §2b 讓負責人成為群組之外的第二條授權路徑之後，「沒有群組」不再等於
    /// 「沒有權限」——只看群組欄的管理者會誤判「這個人沒權限，可以不用管」。
    /// </summary>
    [Fact]
    public void GetUsers_帶出負責主機數()
    {
        var owner = _users.Upsert(new WebUser { Account = "DOMAIN\\owner", Active = true });
        var other = _users.Upsert(new WebUser { Account = "DOMAIN\\other", Active = true });

        _hosts.Upsert(new WebHost { HostName = "SRV-A", Active = true, OwnerUserIds = new List<long> { owner.UserId } });
        _hosts.Upsert(new WebHost { HostName = "SRV-B", Active = true, OwnerUserIds = new List<long> { owner.UserId } });

        var users = Create().GetUsers().ToDictionary(u => u.UserId);

        Assert.Equal(2, users[owner.UserId].OwnedHostCount);
        Assert.Equal(0, users[other.UserId].OwnedHostCount);
    }

    /// <summary>停用主機不算——它已從全站可見範圍排除，算進去會讓盤點數字虛高</summary>
    [Fact]
    public void GetUsers_負責主機數不含停用主機()
    {
        var owner = _users.Upsert(new WebUser { Account = "DOMAIN\\owner", Active = true });
        _hosts.Upsert(new WebHost { HostName = "SRV-A", Active = true, OwnerUserIds = new List<long> { owner.UserId } });
        _hosts.Upsert(new WebHost { HostName = "SRV-OFF", Active = false, OwnerUserIds = new List<long> { owner.UserId } });

        Assert.Equal(1, Create().GetUsers().Single(u => u.UserId == owner.UserId).OwnedHostCount);
    }

    [Fact]
    public void GetUsers_帶出上次登入時間()
    {
        var user = _users.Upsert(new WebUser { Account = "DOMAIN\\wang" });
        Assert.Null(Create().GetUsers().Single().LastLoginAt);

        _users.TouchLogin(user.UserId, new DateTime(2026, 8, 5, 9, 30, 0));

        Assert.Equal(new DateTime(2026, 8, 5, 9, 30, 0), Create().GetUsers().Single().LastLoginAt);
    }

    /// <summary>
    /// 編輯使用者不可清掉上次登入時間——SaveUser 建構全新的 WebUser 交給 Upsert，
    /// 若 LastLoginAt 也走 Upsert 的逐欄覆寫，每次改個顯示名稱就會把它清成 null。
    /// </summary>
    [Fact]
    public void SaveUser_不覆寫上次登入時間()
    {
        var user = _users.Upsert(new WebUser { Account = "DOMAIN\\wang", DisplayName = "舊名" });
        _users.TouchLogin(user.UserId, new DateTime(2026, 8, 5, 9, 30, 0));

        Create().SaveUser(new SaveUserRequest { Account = "DOMAIN\\wang", DisplayName = "新名", Active = true, Version = VersionOf("DOMAIN\\wang") });

        Assert.Equal(new DateTime(2026, 8, 5, 9, 30, 0), _users.Get(user.UserId)!.LastLoginAt);
    }

    private GroupAdminService CreateGroupAdmin() => new(
        _groups, _hostGroups, _access, _users, _hosts, _audit, TestPermissionStamps.Shared);

    [Fact]
    public void 設派工池_內建群組被拒且零寫入()
    {
        var group = _groups.Upsert(new UserGroup
        {
            GroupName = "admin",
            Role = UserRole.Admin,
            Builtin = true,
            Active = true,
            DispatchPool = false
        });

        var groupAdmin = CreateGroupAdmin();
        var ex = Assert.Throws<DomainException>(() => groupAdmin.SetDispatchPool(group.GroupId, true));
        Assert.Equal("系統內建群組不能設為派工池，請改用自建的維運群組。", ex.Message);

        var reread = _groups.Get(group.GroupId)!;
        Assert.False(reread.DispatchPool);
        Assert.DoesNotContain(_audit.Entries, e => e.Action == AuditActions.GroupDispatchPool);
    }

    [Fact]
    public void 設派工池_一般群組成功且寫稽核()
    {
        var group = _groups.Upsert(new UserGroup
        {
            GroupName = "維運一課",
            Role = UserRole.User,
            Builtin = false,
            Active = true,
            DispatchPool = false
        });

        var groupAdmin = CreateGroupAdmin();
        groupAdmin.SetDispatchPool(group.GroupId, true);

        var reread = _groups.Get(group.GroupId)!;
        Assert.True(reread.DispatchPool);

        var entry = Assert.Single(_audit.Entries, e => e.Action == AuditActions.GroupDispatchPool);
        Assert.Equal("維運一課：設為派工池", entry.Summary);
        Assert.Equal("group", entry.TargetKind);
        Assert.Equal(group.GroupId.ToString(), entry.TargetId);

        // 取消派工池
        groupAdmin.SetDispatchPool(group.GroupId, false);
        Assert.False(_groups.Get(group.GroupId)!.DispatchPool);
        var entry2 = _audit.Entries.Last(e => e.Action == AuditActions.GroupDispatchPool);
        Assert.Equal("維運一課：取消派工池", entry2.Summary);
    }

    [Fact]
    public void 設暫停接單_成功且寫稽核()
    {
        var user = _users.Upsert(new WebUser
        {
            Account = "DOMAIN\\carol",
            DisplayName = "卡蘿",
            Active = true,
            DispatchPaused = false
        });

        var service = Create();
        service.SetDispatchPaused(user.UserId, true);

        var reread = _users.Get(user.UserId)!;
        Assert.True(reread.DispatchPaused);

        var entry = Assert.Single(_audit.Entries, e => e.Action == AuditActions.UserDispatchPaused);
        Assert.Equal("DOMAIN\\carol：暫停接單", entry.Summary);
        Assert.Equal("user", entry.TargetKind);
        Assert.Equal(user.UserId.ToString(), entry.TargetId);

        // 恢復接單
        service.SetDispatchPaused(user.UserId, false);
        Assert.False(_users.Get(user.UserId)!.DispatchPaused);
        var entry2 = _audit.Entries.Last(e => e.Action == AuditActions.UserDispatchPaused);
        Assert.Equal("DOMAIN\\carol：恢復接單", entry2.Summary);
    }

    [Fact]
    public void 設暫停接單_使用者不存在回NotFound()
    {
        var service = Create();
        var ex = Assert.Throws<DomainException>(() => service.SetDispatchPaused(99999, true));
        Assert.Equal("找不到這個使用者，可能已被刪除。", ex.Message);
        Assert.DoesNotContain(_audit.Entries, e => e.Action == AuditActions.UserDispatchPaused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 批次新增撞到別人剛建立的帳號_照覆蓋選項處理_其他筆照常(bool overwrite)
    {
        var mine = _groups.Upsert(new UserGroup { GroupName = "甲", Role = UserRole.User, Active = true }).GroupId;
        var theirs = _groups.Upsert(new UserGroup { GroupName = "乙", Role = UserRole.User, Active = true }).GroupId;
        _users.AfterMissedLookup = () => _users.Upsert(new WebUser
        {
            Account = "D\\u1", DisplayName = "先到", Email = "a@x.com", Active = true, GroupIds = new() { theirs }
        });

        var result = Create().BatchCreateUsers(new BatchCreateUsersRequest
        {
            Accounts = new() { "D\\u1", "D\\u2" }, GroupIds = new() { mine }, OverwriteExisting = overwrite
        });

        var user = _users.FindByAccount("D\\u1")!;
        Assert.Equal(("先到", "a@x.com"), (user.DisplayName, user.Email));
        Assert.Equal(overwrite ? new[] { mine } : new[] { theirs }, user.GroupIds);
        Assert.Equal(new[] { "D\\u2" }, result.Created);
        Assert.Equal(overwrite ? new[] { "D\\u1" } : Array.Empty<string>(), result.Overwritten);
        Assert.Equal(overwrite ? Array.Empty<string>() : new[] { "D\\u1" }, result.Skipped);
    }
}
