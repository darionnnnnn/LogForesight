using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>Sentinel 孤兒主機停用（docs/archive/HISTORY.md §1.7）。</summary>
public class NetiqOrphanSweeperTests
{
    private readonly FakeHostStore _hosts = new();

    private WebHost AddNetiq(string ip, long? sentinelId, string? netiqServer = null, bool active = true, string? orphanedFrom = null) =>
        _hosts.Upsert(new WebHost
        {
            HostName = ip, IpAddress = ip, Source = "netiq",
            SentinelId = sentinelId, NetiqServer = netiqServer, Active = active, OrphanedFromSentinel = orphanedFrom
        });

    [Fact]
    public void Sentinel被刪除_停用所屬主機並記原名()
    {
        AddNetiq("10.1.2.11", sentinelId: 99, netiqServer: "SENTINEL-OLD");   // 99 已不存在於現存名單
        AddNetiq("10.1.2.12", sentinelId: 1, netiqServer: "SENTINEL-A");

        var bumps = 0;
        var result = NetiqOrphanSweeper.Sweep(_hosts, new long[] { 1 }, () => bumps++);

        Assert.Equal(1, result.OrphanedCount);
        var orphaned = _hosts.FindByName("10.1.2.11")!;
        Assert.False(orphaned.Active);
        Assert.Equal("SENTINEL-OLD", orphaned.OrphanedFromSentinel);
        Assert.Equal(0, bumps);
        // 名單內的主機不動
        Assert.True(_hosts.FindByName("10.1.2.12")!.Active);
    }

    [Fact]
    public void 空名單有NetIQ主機_安全跳過不停用()
    {
        AddNetiq("10.1.2.11", sentinelId: 1, netiqServer: "SENTINEL-A");

        var result = NetiqOrphanSweeper.Sweep(_hosts, System.Array.Empty<long>());

        Assert.True(result.SkippedForSafety);
        Assert.Equal(0, result.OrphanedCount);
        Assert.True(_hosts.FindByName("10.1.2.11")!.Active);   // 沒被停用
    }

    [Fact]
    public void 待歸屬主機_不受任何Sentinel移除影響()
    {
        AddNetiq("10.1.2.11", sentinelId: null);   // SentinelId = null（待歸屬）

        var result = NetiqOrphanSweeper.Sweep(_hosts, new long[] { 1 });

        Assert.Equal(0, result.OrphanedCount);
        Assert.True(_hosts.FindByName("10.1.2.11")!.Active);
    }

    [Fact]
    public void 人工停用_不被覆寫孤兒標記()
    {
        // Active=false 但沒有孤兒標記＝人工停用；sweeper 不碰
        AddNetiq("10.1.2.11", sentinelId: 99, netiqServer: "SENTINEL-OLD", active: false);

        NetiqOrphanSweeper.Sweep(_hosts, new long[] { 1 });

        Assert.Null(_hosts.FindByName("10.1.2.11")!.OrphanedFromSentinel);
    }

    [Fact]
    public void local來源主機_不受影響()
    {
        _hosts.Upsert(new WebHost { HostName = "MYPC", Source = "local", Active = true });

        NetiqOrphanSweeper.Sweep(_hosts, new long[] { 1 });

        Assert.True(_hosts.FindByName("MYPC")!.Active);
    }

    [Fact]
    public void 批次作業_孤兒主機仍被正確停用且寫入()
    {
        AddNetiq("10.1.2.20", sentinelId: 99, netiqServer: "SENTINEL-OLD");
        AddNetiq("10.1.2.21", sentinelId: 99, netiqServer: "SENTINEL-OLD");

        var result = NetiqOrphanSweeper.Sweep(_hosts, new long[] { 1 });

        Assert.Equal(2, result.OrphanedCount);
        Assert.False(_hosts.FindByName("10.1.2.20")!.Active);
        Assert.Equal("SENTINEL-OLD", _hosts.FindByName("10.1.2.20")!.OrphanedFromSentinel);
        Assert.False(_hosts.FindByName("10.1.2.21")!.Active);
    }

    [Fact]
    public void 有負責人的孤兒主機停用_推進權限版本()
    {
        AddNetiq("10.1.2.22", sentinelId: 99, netiqServer: "SENTINEL-OLD");
        _hosts.GetAll().Single(h => h.HostName == "10.1.2.22").OwnerUserIds = new List<long> { 7 };
        var bumps = 0;

        NetiqOrphanSweeper.Sweep(_hosts, new long[] { 1 }, () => bumps++);

        Assert.Equal(1, bumps);
    }
}

/// <summary>
/// NetIQ 主動探索匯入（docs/archive/HISTORY.md §1；docs/archive/HISTORY.md 定案 7）。
/// 勾選送出即立即落盤，不再有排入佇列/取消的中間狀態。
/// </summary>
public class NetiqDiscoveryServiceTests
{
    private readonly FakeHostStore _hosts = new();
    private readonly FakeHostGroupStore _hostGroups = new();
    private readonly FakeSentinelStore _sentinels = new();
    private readonly FakeImportLogStore _importLogs = new();
    private readonly RecordingAuditService _audit = new();

    // FakeClient 已搬到 TestDoubles\NetiqFakes.cs。

    private static List<NetiqSubnetGroupAssignment> SkipAll() =>
        new() { new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = "skip" } };

    private NetiqDiscoveryService Create(FakeClient client, params SentinelServer[] servers) =>
        new(new FakeNetiqServerCatalog(servers), client, _hosts, _hostGroups, _sentinels,
            _importLogs, new FakeCurrentUser(), _audit, TestPermissionStamps.Shared);

    private const string AnySubnet = "10.1.2";

    private static SentinelServer Discoverable(string name) =>
        new() { Name = name, BaseUrl = "https://x", Username = "u", Password = "p" };

    [Fact]
    public async System.Threading.Tasks.Task 掃描_依網段分組並標記已登錄()
    {
        _hosts.Upsert(new WebHost { HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq", NetiqServer = "S1" });

        var svc = Create(new FakeClient(("SRV-A", "10.1.2.11"), ("SRV-B", "10.1.2.12"), ("AP-1", "10.9.9.5")),
            Discoverable("S1"));
        var result = await svc.ScanAsync("S1", AnySubnet, default);

        Assert.Equal(3, result.TotalCount);
        Assert.Equal(2, result.Subnets.Count);   // 10.1.2.0/24 與 10.9.9.0/24
        var sub = result.Subnets.First(s => s.Cidr == "10.1.2.0/24");
        Assert.Equal(1, sub.ExistingCount);
        Assert.True(sub.Hosts.First(h => h.IpAddress == "10.1.2.11").Exists);
        Assert.False(sub.Hosts.First(h => h.IpAddress == "10.1.2.12").Exists);
    }

    // ── 重掃增量：已登錄主機在 Sentinel 端就排除（docs/archive/NETIQ-DISCOVERY-PLAN-2026-08-06.md §3.3）──

    /// <summary>
    /// 重掃時已登錄主機不必重新「發現」——在 server 端排除掉，沒有新主機時一次查詢就結束。
    /// 它們由 Service 合成回結果，所以精靈畫面的「既有／新發現」分組完全不變。
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task 重掃_已登錄主機不重查但仍出現在結果中()
    {
        var sentinel = _sentinels.Upsert(new Sentinel { Name = "S1", BaseUrl = "https://x", Active = true });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", DisplayName = "SRV-A",
            Source = "netiq", NetiqServer = "S1", SentinelId = sentinel.SentinelId
        });

        // client 只回新主機（真實 client 因 NOT 子句本來就查不到已登錄的那台）
        var client = new FakeClient(("SRV-A", "10.1.2.11"), ("SRV-B", "10.1.2.12"));
        var result = await Create(client, Discoverable("S1")).ScanAsync("S1", AnySubnet, default);

        // 已登錄的那台被當成 knownIps 傳下去
        Assert.Equal(new[] { "10.1.2.11" }, client.LastKnownIps);

        // 但畫面上兩台都在，且已登錄的那台標為既有
        var sub = Assert.Single(result.Subnets);
        Assert.Equal(2, sub.Hosts.Count);
        Assert.True(sub.Hosts.First(h => h.IpAddress == "10.1.2.11").Exists);
        Assert.False(sub.Hosts.First(h => h.IpAddress == "10.1.2.12").Exists);
        // 合成回來的顯示名稱取主機清單的 DisplayName（比事件裡的 sn 可靠）
        Assert.Equal("SRV-A", sub.Hosts.First(h => h.IpAddress == "10.1.2.11").HostName);
    }

    /// <summary>
    /// **孤兒主機不算已登錄**：它出現在掃描結果裡是有意義的訊號（「被標為孤兒的主機
    /// 又在回報事件了」正是「重疊復活」要抓的）。把它排除掉再無條件合成回去，
    /// 等於宣稱它還活著——那是假訊息。
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task 重掃_孤兒主機不列入排除清單()
    {
        var sentinel = _sentinels.Upsert(new Sentinel { Name = "S1", BaseUrl = "https://x", Active = true });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq",
            SentinelId = sentinel.SentinelId, Active = false, OrphanedFromSentinel = "SENTINEL-OLD"
        });

        var client = new FakeClient(("SRV-A", "10.1.2.11"));
        var result = await Create(client, Discoverable("S1")).ScanAsync("S1", AnySubnet, default);

        Assert.Empty(client.LastKnownIps!);
        // 真的掃到了才標重疊復活
        Assert.True(result.Subnets[0].Hosts[0].OrphanOverlap);
    }

    /// <summary>其他 Sentinel 轄下的主機不該被排除——它們對這台而言就是未知主機</summary>
    [Fact]
    public async System.Threading.Tasks.Task 重掃_別台Sentinel的主機不列入排除清單()
    {
        _sentinels.Upsert(new Sentinel { Name = "S1", BaseUrl = "https://x", Active = true });
        var s2 = _sentinels.Upsert(new Sentinel { Name = "S2", BaseUrl = "https://y", Active = true });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq", SentinelId = s2.SentinelId
        });

        var client = new FakeClient(("SRV-A", "10.1.2.11"));
        await Create(client, Discoverable("S1")).ScanAsync("S1", AnySubnet, default);

        Assert.Empty(client.LastKnownIps!);
    }

    /// <summary>不同網段的已登錄主機不列入排除——排除清單只該涵蓋本次掃描的網段</summary>
    [Fact]
    public async System.Threading.Tasks.Task 重掃_網段外的已登錄主機不列入排除清單()
    {
        var sentinel = _sentinels.Upsert(new Sentinel { Name = "S1", BaseUrl = "https://x", Active = true });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.9.9.5", IpAddress = "10.9.9.5", Source = "netiq", SentinelId = sentinel.SentinelId
        });

        var client = new FakeClient(("SRV-B", "10.1.2.12"));
        await Create(client, Discoverable("S1")).ScanAsync("S1", AnySubnet, default);

        Assert.Empty(client.LastKnownIps!);
    }

    [Fact]
    public async System.Threading.Tasks.Task 掃描_孤兒主機標記重疊()
    {
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq",
            Active = false, OrphanedFromSentinel = "SENTINEL-OLD"
        });

        var svc = Create(new FakeClient(("SRV-A", "10.1.2.11")), Discoverable("S1"));
        var result = await svc.ScanAsync("S1", AnySubnet, default);

        var host = result.Subnets[0].Hosts[0];
        Assert.True(host.OrphanOverlap);
        Assert.Equal("SENTINEL-OLD", host.OrphanedFrom);
        Assert.Equal(1, result.Subnets[0].OrphanOverlapCount);
    }

    [Fact]
    public async System.Threading.Tasks.Task 匯入_立即落盤主機異動()
    {
        var sentinel = _sentinels.Upsert(new Sentinel { Name = "S1" });
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        var result = svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() });

        Assert.Equal("S1", result.ServerName);
        Assert.Equal(1, result.Added);
        var added = _hosts.FindByName("10.1.2.50");
        Assert.NotNull(added);   // 立即落盤，不用等批次
        Assert.Equal(sentinel.SentinelId, added!.SentinelId);
    }

    [Fact]
    public async System.Threading.Tasks.Task 匯入_只接受掃描過的IP()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        // 塞一個沒掃描到的 IP，應被忽略；若因此變成空清單則直接擋下
        Assert.Throws<DomainException>(() =>
            svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.9.9.9" } }));
    }

    [Fact]
    public async System.Threading.Tasks.Task 匯入_記入匯入紀錄()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() });

        var log = Assert.Single(_importLogs.Entries);
        Assert.Equal("Netiq", log.Kind);
        Assert.Equal("S1", log.FileName);   // 沒有檔案可言，借這個欄位顯示來源 Sentinel
        Assert.Equal(1, log.AddedCount);
    }

    /// <summary>
    /// 一批掃描結果只套用一次。回應在半路遺失時，瀏覽器會自動重送、使用者也會再按一次：
    /// 相同內容回上一次的結果（授權靠它的群組清單接下去），不同內容擋下；兩者都不再套用、也不多記一筆
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_同一批掃描結果只套用一次_重送相同內容回上一次的結果()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50"), ("SRV-B", "10.1.2.51")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);
        NetiqImportRequest Request(params string[] ips) => new()
        {
            Token = scan.Token,
            SelectedIps = ips.ToList(),
            GroupAssignments = new() { new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = "new", NewGroupName = "機房A" } }
        };

        var first = svc.Import(Request("10.1.2.50"));
        var again = svc.Import(Request("10.1.2.50"));
        var other = Assert.Throws<DomainException>(() => svc.Import(Request("10.1.2.50", "10.1.2.51")));

        Assert.Equal((1, 0, 1), (again.Added, again.Updated, again.ImportedCount));
        Assert.Equal(first.AssignedGroupIds, again.AssignedGroupIds);
        Assert.Single(again.AssignedGroupIds);
        Assert.Contains("已經匯入過", other.Message);
        Assert.Equal(ApiErrorCodes.Conflict, other.Code);   // 畫面靠 409 分辨「先前已經匯完」與「這次沒有完成」
        Assert.Null(_hosts.FindByName("10.1.2.51"));
        Assert.Single(_importLogs.Entries);
    }

    /// <summary>被拒絕的匯入不算用掉：補齊後同一批掃描結果可以再送</summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_被拒絕後補齊可以再送()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        Assert.Throws<DomainException>(() => svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" } }));
        var result = svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() });

        Assert.Equal(1, result.Added);
    }

    /// <summary>重送只認整份內容：同一批 IP 改了群組也是不同內容，不能默默回上一次的結果</summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_同一批IP改了群組再送_擋下()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);
        NetiqImportRequest Request(string mode) => new()
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.50" },
            GroupAssignments = new() { new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = mode, NewGroupName = "機房A" } }
        };
        svc.Import(Request("new"));

        var ex = Assert.Throws<DomainException>(() => svc.Import(Request("skip")));

        Assert.Contains("已經匯入過", ex.Message);
    }

    /// <summary>
    /// 紀錄寫不進去時使用者會再按一次：要拿到這次真正的結果。重新套用的話，剛新增的主機會變成既有主機，勾選的授權就沒有對象
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_紀錄寫入失敗後重送_回原本的結果()
    {
        var svc = new NetiqDiscoveryService(
            new FakeNetiqServerCatalog(Discoverable("S1")), new FakeClient(("SRV-A", "10.1.2.50")), _hosts, _hostGroups, _sentinels,
            new FailingImportLogStore(), new FakeCurrentUser(), _audit, TestPermissionStamps.Shared);
        var scan = await svc.ScanAsync("S1", AnySubnet, default);
        NetiqImportRequest Request() => new()
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.50" },
            GroupAssignments = new() { new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = "new", NewGroupName = "機房A" } }
        };

        Assert.Throws<InvalidOperationException>(() => svc.Import(Request()));
        var again = svc.Import(Request());

        Assert.Equal((1, 0), (again.Added, again.Updated));
        Assert.Single(again.AssignedGroupIds);
    }

    private sealed class FailingImportLogStore : IImportLogStore
    {
        public void Append(ImportLogEntry entry) => throw new InvalidOperationException("db");
        public List<ImportLogEntry> GetRecent(int count) => new();
        public int Prune(int retentionDays) => 0;
    }

    /// <summary>瀏覽器自動重送時，第二個請求會在第一個還沒做完時就到：要等它做完、拿同一份結果，不能各套用一次</summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_第一次還沒做完又送來_等它做完回同一份結果()
    {
        var audit = new PausingAuditService();
        var svc = new NetiqDiscoveryService(
            new FakeNetiqServerCatalog(Discoverable("S1")), new FakeClient(("SRV-A", "10.1.2.50")), _hosts, _hostGroups, _sentinels,
            _importLogs, new FakeCurrentUser(), audit, TestPermissionStamps.Shared);
        var scan = await svc.ScanAsync("S1", AnySubnet, default);
        NetiqImportRequest Request() => new()
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.50" },
            GroupAssignments = new() { new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = "new", NewGroupName = "機房A" } }
        };

        var first = Task.Run(() => svc.Import(Request()));
        Assert.True(audit.Paused.Wait(TimeSpan.FromSeconds(30)), "第一次要停在建好群組、還沒寫主機的地方");
        Thread? resender = null;
        var resend = Task.Factory.StartNew(() => { resender = Thread.CurrentThread; return svc.Import(Request()); }, TaskCreationOptions.LongRunning);
        SpinWait.SpinUntil(() => resend.IsCompleted || resender?.ThreadState.HasFlag(ThreadState.WaitSleepJoin) == true, TimeSpan.FromSeconds(30));
        audit.Resume.Set();

        Assert.Same(await first, await resend);
        Assert.Single(_importLogs.Entries);
    }

    /// <summary>第一次寫稽核（建立新群組）時停住，讓第二個請求在匯入做到一半時送到</summary>
    private sealed class PausingAuditService : IAuditService
    {
        public ManualResetEventSlim Paused { get; } = new();
        public ManualResetEventSlim Resume { get; } = new();

        public void Record(string action, string summary, string? targetKind = null, string? targetId = null,
            object? detail = null, AuditResult result = AuditResult.Ok)
        {
            if (Paused.IsSet) return;
            Paused.Set();
            Resume.Wait(TimeSpan.FromSeconds(30));
        }

        public void RecordAuth(string action, string account, long? userId, string summary, AuditResult result) { }
        public void RecordSystem(string action, string summary, string? targetKind = null, string? targetId = null) { }
    }

    /// <summary>重送期限從匯入那一刻起算：挑主機花掉的時間不吃掉它；過了期限照樣清掉，不留在記憶體</summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_重送期限從匯入時間起算()
    {
        var registry = new NetiqDiscoveryService.ScanRegistry();
        var svc = new NetiqDiscoveryService(
            new FakeNetiqServerCatalog(Discoverable("S1")), new FakeClient(("SRV-A", "10.1.2.50")), _hosts, _hostGroups, _sentinels,
            _importLogs, new FakeCurrentUser(), _audit, TestPermissionStamps.Shared, registry);
        var scan = await svc.ScanAsync("S1", AnySubnet, default);
        NetiqImportRequest Request() => new() { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() };
        svc.Import(Request());

        registry.Pending[scan.Token] = registry.Pending[scan.Token] with { CreatedAt = DateTime.Now.AddMinutes(-31) };
        Assert.Equal(1, svc.Import(Request()).Added);

        var pending = registry.Pending[scan.Token];
        pending.Imported = pending.Imported!.Value with { At = DateTime.Now.AddMinutes(-31) };
        Assert.Contains("已逾期", Assert.Throws<DomainException>(() => svc.Import(Request())).Message);
        Assert.Empty(registry.Pending);
    }

    /// <summary>批次套用邏輯（NetiqImportApplier）：重疊主機復活保留 HostId 與關聯</summary>
    [Fact]
    public void 套用_重疊主機復活保留HostId與關聯()
    {
        var sentinels = new FakeSentinelStore();
        var newSentinel = sentinels.Upsert(new Sentinel { Name = "SENTINEL-NEW" });

        var orphan = _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq",
            Active = false, OrphanedFromSentinel = "SENTINEL-OLD",
            GroupIds = new List<long> { 5 }, OwnerUserIds = new List<long> { 9 }
        });

        var bumps = 0;
        var outcome = NetiqImportApplier.Apply(
            "SENTINEL-NEW", new[] { "10.1.2.11" }, _hosts, sentinels,
            permissionVersionBump: () => bumps++);

        Assert.Equal(1, outcome.Revived);
        var revived = _hosts.FindByName("10.1.2.11")!;
        Assert.Equal(orphan.HostId, revived.HostId);       // 同 HostId
        Assert.True(revived.Active);
        Assert.Null(revived.OrphanedFromSentinel);
        Assert.Equal("SENTINEL-NEW", revived.NetiqServer);
        Assert.Equal(newSentinel.SentinelId, revived.SentinelId);
        Assert.Equal(new[] { 5L }, revived.GroupIds);       // 群組保留
        Assert.Equal(new[] { 9L }, revived.OwnerUserIds);   // 負責人保留
        Assert.Equal(1, bumps);
    }

    [Fact]
    public void 套用_一般停用主機復活且有負責人_推進權限版本()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "SENTINEL-NEW" });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq",
            Active = false, OwnerUserIds = new List<long> { 10 }
        });
        var bumps = 0;

        var outcome = NetiqImportApplier.Apply(
            "SENTINEL-NEW", new[] { "10.1.2.12" }, _hosts, sentinels,
            permissionVersionBump: () => bumps++);

        Assert.Equal(1, outcome.Updated);
        Assert.True(_hosts.FindByName("10.1.2.12")!.Active);
        Assert.Equal(1, bumps);
    }

    /// <summary>剛匯入、還沒分析過的主機有 24 小時寬限，不能一匯入就算「未回報」</summary>
    [Fact]
    public void 套用_新主機有建立時間_剛匯入不算未回報()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        NetiqImportApplier.Apply("S1", new[] { "10.1.2.70" }, _hosts, sentinels);

        var host = _hosts.FindByName("10.1.2.70")!;
        Assert.False(HostAdminService.IsSilent(host, DateTime.Now));
        Assert.True(HostAdminService.IsSilent(host, DateTime.Now.AddHours(25)));
    }

    // ── 掃描匯入的 OS（docs/LINUX-RULES.md §3：只套用在本次新增的主機）──────

    [Fact]
    public void 套用_新主機採用精靈選定的OS()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });

        NetiqImportApplier.Apply("S1", new[] { "10.1.2.60" }, _hosts, sentinels, os: "linux");

        Assert.Equal("linux", _hosts.FindByName("10.1.2.60")!.Os);
    }

    [Fact]
    public void 套用_未指定OS時新主機預設windows()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });

        NetiqImportApplier.Apply("S1", new[] { "10.1.2.61" }, _hosts, sentinels);

        Assert.Equal("windows", _hosts.FindByName("10.1.2.61")!.Os);
    }

    /// <summary>
    /// 既有主機的 OS 一律不動——與群組指派同一原則：匯入不是隱性改設定。
    /// 改 OS 等於把這台主機的偵測面整個換掉，靜默改掉是很難察覺的行為變更。
    /// </summary>
    [Fact]
    public void 套用_既有主機的OS不被匯入改動()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        _hosts.Upsert(new WebHost { HostName = "10.1.2.62", IpAddress = "10.1.2.62", Source = "netiq", Os = "linux" });

        NetiqImportApplier.Apply("S1", new[] { "10.1.2.62" }, _hosts, sentinels, os: "windows");

        Assert.Equal("linux", _hosts.FindByName("10.1.2.62")!.Os);
    }

    [Fact]
    public void 套用_復活的孤兒主機OS也不被匯入改動()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "SENTINEL-NEW" });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.63", IpAddress = "10.1.2.63", Source = "netiq",
            Active = false, OrphanedFromSentinel = "SENTINEL-OLD", Os = "linux"
        });

        var outcome = NetiqImportApplier.Apply("SENTINEL-NEW", new[] { "10.1.2.63" }, _hosts, sentinels, os: "windows");

        Assert.Equal(1, outcome.Revived);
        Assert.Equal("linux", _hosts.FindByName("10.1.2.63")!.Os);
    }

    // ── 掃描匯入的分級（回饋十九輪批次G：只套用在本次新增的主機，同 OS 原則）────

    [Fact]
    public void 套用_新主機依指定分級登錄()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });

        NetiqImportApplier.Apply("S1", new[] { "10.1.2.64" }, _hosts, sentinels, tier: "core");

        Assert.Equal("core", _hosts.FindByName("10.1.2.64")!.Tier);
    }

    [Fact]
    public void 套用_未指定分級時新主機預設standard()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });

        NetiqImportApplier.Apply("S1", new[] { "10.1.2.65" }, _hosts, sentinels);

        Assert.Equal("standard", _hosts.FindByName("10.1.2.65")!.Tier);
    }

    [Fact]
    public void 套用_既有主機的分級不被匯入改動()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        _hosts.Upsert(new WebHost { HostName = "10.1.2.66", IpAddress = "10.1.2.66", Source = "netiq", Tier = "core" });

        NetiqImportApplier.Apply("S1", new[] { "10.1.2.66" }, _hosts, sentinels, tier: "test");

        Assert.Equal("core", _hosts.FindByName("10.1.2.66")!.Tier);
    }

    [Fact]
    public void 套用_新主機以IP為HostName登錄()
    {
        var sentinels = new FakeSentinelStore();
        var s1 = sentinels.Upsert(new Sentinel { Name = "S1" });

        var outcome = NetiqImportApplier.Apply("S1", new[] { "10.1.2.50" }, _hosts, sentinels);

        Assert.Equal(1, outcome.Added);
        var added = _hosts.FindByName("10.1.2.50")!;
        Assert.Equal("netiq", added.Source);
        Assert.Equal("S1", added.NetiqServer);
        Assert.Equal(s1.SentinelId, added.SentinelId);
    }

    /// <summary>回饋十七輪批次D：Apply 改成一次 MutateBatch 完成整批新增，同批內多台新主機的
    /// HostId 不該撞號——批內遞增（見 NetiqImportApplier.ApplyToList 的 nextId 變數）取代原本
    /// 逐台呼叫 Store.Upsert 各自配發 ID。</summary>
    [Fact]
    public void 套用_同批新增多台主機時HostId不重號()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        var ips = Enumerable.Range(0, 20).Select(i => $"10.1.3.{i}").ToArray();

        var outcome = NetiqImportApplier.Apply("S1", ips, _hosts, sentinels);

        Assert.Equal(20, outcome.Added);
        var hostIds = ips.Select(ip => _hosts.FindByName(ip)!.HostId).ToList();
        Assert.Equal(hostIds.Count, hostIds.Distinct().Count());
    }

    [Fact]
    public void 套用_既有主機更新Sentinel歸屬()
    {
        var sentinels = new FakeSentinelStore();
        var newSentinel = sentinels.Upsert(new Sentinel { Name = "NEW" });

        _hosts.Upsert(new WebHost { HostName = "10.1.2.50", IpAddress = "10.1.2.50", Source = "netiq", NetiqServer = "OLD", Active = false });

        var outcome = NetiqImportApplier.Apply("NEW", new[] { "10.1.2.50" }, _hosts, sentinels);

        Assert.Equal(1, outcome.Updated);
        var updated = _hosts.FindByName("10.1.2.50")!;
        Assert.Equal("NEW", updated.NetiqServer);
        Assert.Equal(newSentinel.SentinelId, updated.SentinelId);
        Assert.True(updated.Active);
    }

    /// <summary>ServerName 對不到現存的 Sentinel（已被刪除）時，SentinelId 維持 null 但不阻斷整批匯入</summary>
    [Fact]
    public void 套用_ServerName對不到現存Sentinel_SentinelId維持null不阻斷匯入()
    {
        var outcome = NetiqImportApplier.Apply("已刪除的Sentinel", new[] { "10.1.2.70" }, _hosts, new FakeSentinelStore());

        Assert.Equal(1, outcome.Added);
        var added = _hosts.FindByName("10.1.2.70")!;
        Assert.Null(added.SentinelId);
        Assert.Equal("已刪除的Sentinel", added.NetiqServer);
    }

    [Fact]
    public async System.Threading.Tasks.Task 掃描_未設定帳密的Sentinel擋下()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.50")),
            new SentinelServer { Name = "S1" });   // 無帳密

        await Assert.ThrowsAsync<DomainException>(() => svc.ScanAsync("S1", AnySubnet, default));
    }

    // ── 套用：網段群組指派（docs/archive/HISTORY.md 定案 8） ─────────────

    [Fact]
    public void 套用_新主機依網段指派套用群組()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });

        var outcome = NetiqImportApplier.Apply(
            "S1", new[] { "10.1.2.11", "10.9.9.5" }, _hosts, sentinels,
            groupByIp: new Dictionary<string, long?> { ["10.1.2.11"] = 7L });

        Assert.Equal(2, outcome.Added);
        Assert.Equal(new[] { 7L }, _hosts.FindByName("10.1.2.11")!.GroupIds);
        Assert.Empty(_hosts.FindByName("10.9.9.5")!.GroupIds);   // 未指派＝未分組
    }

    [Fact]
    public void 套用_既有主機的群組不受網段指派影響()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });

        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq",
            NetiqServer = "OLD", Active = true, GroupIds = new List<long> { 5 }
        });

        var outcome = NetiqImportApplier.Apply(
            "S1", new[] { "10.1.2.11" }, _hosts, sentinels,
            groupByIp: new Dictionary<string, long?> { ["10.1.2.11"] = 99L });

        Assert.Equal(1, outcome.Updated);
        Assert.Equal(new[] { 5L }, _hosts.FindByName("10.1.2.11")!.GroupIds);   // 群組不動
    }

    [Fact]
    public async System.Threading.Tasks.Task 匯入_網段指派existing套用到新主機()
    {
        var groupId = _hostGroups.Upsert(new HostGroup { GroupName = "既有群組" }).GroupId;
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.11"), ("SRV-B", "10.9.9.5")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        svc.Import(new NetiqImportRequest
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.11", "10.9.9.5" },
            GroupAssignments = new()
            {
                new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = "existing", HostGroupId = groupId },
                new NetiqSubnetGroupAssignment { Cidr = "10.9.9.0/24", Mode = "skip" }
            }
        });

        Assert.Equal(new[] { groupId }, _hosts.FindByName("10.1.2.11")!.GroupIds);
        Assert.Empty(_hosts.FindByName("10.9.9.5")!.GroupIds);
    }

    [Fact]
    public async System.Threading.Tasks.Task 匯入_網段指派new自動建立群組()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.11")), Discoverable("S1"));
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        svc.Import(new NetiqImportRequest
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.11" },
            GroupAssignments = new()
            {
                new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = "new", NewGroupName = "新建群組" }
            }
        });

        var created = _hostGroups.FindByName("新建群組");
        Assert.NotNull(created);
        Assert.Equal(new[] { created!.GroupId }, _hosts.FindByName("10.1.2.11")!.GroupIds);
    }

    // ── 探索掃描回填真實機器名（docs/NETIQ-API-REFERENCE.md §3.4：網段範圍掃描投影 sn 欄位）──

    [Fact]
    public async System.Threading.Tasks.Task 匯入_新主機帶入掃描時取得的真實機器名()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        var svc = new NetiqDiscoveryService(
            new FakeNetiqServerCatalog(Discoverable("S1")),
            new FakeClient(("srv-dc01", "10.1.2.50")), _hosts, _hostGroups, sentinels,
            _importLogs, new FakeCurrentUser(), _audit, TestPermissionStamps.Shared);
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() });

        Assert.Equal("srv-dc01", _hosts.FindByName("10.1.2.50")!.DisplayName);
    }

    /// <summary>
    /// 掃描沒拿到 sn 時 <c>NetiqDiscoveredHost.HostName</c> 會退回 IP，但那不是名字——寫成
    /// DisplayName 會讓主機頁顯示「10.1.2.50（10.1.2.50）」這種廢話，也讓夜間批次 TouchNetiq
    /// 之後補到的真名看起來像是被人改過。名字未知就維持 null，等批次回填。
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task 匯入_掃描未取得機器名時DisplayName維持空白而非填入IP()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        var svc = new NetiqDiscoveryService(
            new FakeNetiqServerCatalog(Discoverable("S1")),
            new FakeClient(("10.1.2.50", "10.1.2.50")), _hosts, _hostGroups, sentinels,
            _importLogs, new FakeCurrentUser(), _audit, TestPermissionStamps.Shared);
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() });

        Assert.Null(_hosts.FindByName("10.1.2.50")!.DisplayName);
    }

    [Fact]
    public async System.Threading.Tasks.Task 匯入_既有主機的DisplayName不被掃描結果覆蓋()
    {
        var sentinels = new FakeSentinelStore();
        sentinels.Upsert(new Sentinel { Name = "S1" });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.50", IpAddress = "10.1.2.50", Source = "netiq",
            NetiqServer = "OLD", Active = false, DisplayName = "人工核對過的名稱"
        });
        var svc = new NetiqDiscoveryService(
            new FakeNetiqServerCatalog(Discoverable("S1")),
            new FakeClient(("掃描回報的不同名稱", "10.1.2.50")), _hosts, _hostGroups, sentinels,
            _importLogs, new FakeCurrentUser(), _audit, TestPermissionStamps.Shared);
        var scan = await svc.ScanAsync("S1", AnySubnet, default);

        svc.Import(new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.50" }, GroupAssignments = SkipAll() });

        // 既有主機（含復活的孤兒）：更新只動 NetiqServer/SentinelId/Active，DisplayName 不動——
        // 同 groupByIp/os 一致原則，匯入不隱性改既有主機欄位
        Assert.Equal("人工核對過的名稱", _hosts.FindByName("10.1.2.50")!.DisplayName);
    }

    // ── 背景工作模式（B3 規格）──────────────────────────────────────────────

    private static async Task<NetiqScanJobDto> WaitForJobAsync(
        NetiqDiscoveryService svc, string jobId, Func<NetiqScanJobDto, bool> condition, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var status = svc.GetScanStatus(jobId);
            if (condition(status)) return status;
            await Task.Yield();
        }
        return svc.GetScanStatus(jobId);
    }

    [Fact]
    public async Task StartScan_立即回傳JobId且狀態為running()
    {
        var tcs = new TaskCompletionSource<NetiqDiscoveryResult>();
        var client = new FakeClient((s, p, ct, k, prog, b) => tcs.Task);
        var svc = Create(client, Discoverable("S1"));

        var jobId = svc.StartScan("S1", AnySubnet);

        Assert.False(string.IsNullOrWhiteSpace(jobId));
        var status = svc.GetScanStatus(jobId);
        Assert.Equal(jobId, status.JobId);
        Assert.Equal("running", status.Status);

        // 必須等背景工作收尾才結束：Jobs 是行程內共用的靜態狀態，留下 running 的工作
        // 會讓下一個測試的 StartScan 撞上「已有掃描進行中」而間歇性失敗。
        tcs.SetResult(new NetiqDiscoveryResult());
        await WaitForJobAsync(svc, jobId, j => j.Status != "running");
    }

    [Fact]
    public async Task 背景掃描_完成後GetScanStatus回completed且帶Result()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.11"), ("SRV-B", "10.1.2.12")), Discoverable("S1"));

        var jobId = svc.StartScan("S1", AnySubnet);

        var finalStatus = await WaitForJobAsync(svc, jobId, j => j.Status == "completed");
        Assert.Equal("completed", finalStatus.Status);
        Assert.NotNull(finalStatus.Result);
        Assert.Equal(2, finalStatus.Result.TotalCount);
        Assert.Single(finalStatus.Result.Subnets);
    }

    [Fact]
    public async Task StartScan_同時只允許一個進行中的工作()
    {
        var tcs = new TaskCompletionSource<NetiqDiscoveryResult>();
        var client = new FakeClient((s, p, ct, k, prog, b) => tcs.Task);
        var svc = Create(client, Discoverable("S1"));

        var jobId = svc.StartScan("S1", AnySubnet);

        var ex = Assert.Throws<DomainException>(() => svc.StartScan("S1", AnySubnet));
        Assert.Contains("已有掃描進行中", ex.Message);

        // 同上：不等工作收尾就結束，會把 running 狀態留給下一個測試。
        tcs.SetResult(new NetiqDiscoveryResult());
        await WaitForJobAsync(svc, jobId, j => j.Status != "running");
    }

    [Fact]
    public async Task 背景掃描_前一個工作完成後可以再開新的()
    {
        var svc = Create(new FakeClient(("SRV-A", "10.1.2.11")), Discoverable("S1"));

        var jobId1 = svc.StartScan("S1", AnySubnet);
        var final1 = await WaitForJobAsync(svc, jobId1, j => j.Status == "completed");
        Assert.Equal("completed", final1.Status);

        var jobId2 = svc.StartScan("S1", AnySubnet);
        Assert.NotEqual(jobId1, jobId2);
        var final2 = await WaitForJobAsync(svc, jobId2, j => j.Status == "completed");
        Assert.Equal("completed", final2.Status);
    }

    [Fact]
    public void StartScan_找不到Sentinel時立刻擲錯()
    {
        var svc = Create(new FakeClient(), Discoverable("S1"));

        var ex = Assert.Throws<DomainException>(() => svc.StartScan("NOT_EXIST", AnySubnet));
        Assert.Contains("找不到 Sentinel", ex.Message);
    }

    [Fact]
    public void StartScan_未設定探索帳密時立刻擲錯()
    {
        var svc = Create(new FakeClient(), new SentinelServer { Name = "S1" });

        var ex = Assert.Throws<DomainException>(() => svc.StartScan("S1", AnySubnet));
        Assert.Contains("尚未設定探索帳密", ex.Message);
    }

    [Fact]
    public async Task 背景掃描_假Client擲例外時工作狀態為failed且帶Error()
    {
        var client = new FakeClient(new NetiqDiscoveryException("Sentinel 連線逾時"));
        var svc = Create(client, Discoverable("S1"));

        var jobId = svc.StartScan("S1", AnySubnet);

        var finalStatus = await WaitForJobAsync(svc, jobId, j => j.Status == "failed");
        Assert.Equal("failed", finalStatus.Status);
        Assert.Equal("Sentinel 連線逾時", finalStatus.Error);
    }

    [Fact]
    public async Task CancelScan_取消後工作狀態為canceled()
    {
        var client = new FakeClient(async (s, p, ct, k, prog, b) =>
        {
            var tcs = new TaskCompletionSource<NetiqDiscoveryResult>();
            using (ct.Register(() => tcs.TrySetCanceled()))
            {
                return await tcs.Task;
            }
        });
        var svc = Create(client, Discoverable("S1"));

        var jobId = svc.StartScan("S1", AnySubnet);
        svc.CancelScan(jobId);

        var finalStatus = await WaitForJobAsync(svc, jobId, j => j.Status == "canceled");
        Assert.Equal("canceled", finalStatus.Status);
    }

    [Fact]
    public void GetScanStatus_查不存在的jobId擲驗證錯誤()
    {
        var svc = Create(new FakeClient(), Discoverable("S1"));

        var ex = Assert.Throws<DomainException>(() => svc.GetScanStatus("NON_EXISTING_JOB_ID"));
        Assert.Contains("掃描工作不存在或已逾期", ex.Message);
    }

    [Fact]
    public async Task 背景掃描_進度回報有被傳遞()
    {
        var tcs = new TaskCompletionSource<NetiqDiscoveryResult>();
        var client = new FakeClient((s, p, ct, k, prog, b) =>
        {
            prog?.Invoke("主掃描中", 3);
            return tcs.Task;
        });
        var svc = Create(client, Discoverable("S1"));

        var jobId = svc.StartScan("S1", AnySubnet);

        var progressStatus = await WaitForJobAsync(svc, jobId, j => j.Stage == "主掃描中" && j.HostsFound == 3);
        Assert.Equal("主掃描中", progressStatus.Stage);
        Assert.Equal(3, progressStatus.HostsFound);

        // 同上：等工作收尾，不把 running 狀態留給下一個測試。
        tcs.SetResult(new NetiqDiscoveryResult());
        await WaitForJobAsync(svc, jobId, j => j.Status != "running");
    }

    [Fact]
    public async Task 既有呼叫端不傳新可選參數時行為不變()
    {
        var client = new FakeClient(("SRV-A", "10.1.2.11"));
        var svc = Create(client, Discoverable("S1"));

        var result = await svc.ScanAsync("S1", AnySubnet, default);

        Assert.Equal(1, result.TotalCount);
        Assert.Null(client.LastProgressCallback);
        Assert.Null(client.LastTotalBudgetSecondsOverride);
    }
}
