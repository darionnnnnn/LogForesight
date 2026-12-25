using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>NetIQ 掃描匯入 API 契約：指派必填、400 零寫入、授權群組只含新主機、已併入主機忽略。</summary>
public class NetiqImportContractTests
{
    private readonly FakeHostStore _hosts = new();
    private readonly FakeHostGroupStore _groups = new();
    private readonly RecordingAuditService _audit = new();
    private readonly FakeImportLogStore _logs = new();

    private NetiqDiscoveryService Create(params (string Name, string Ip)[] found) =>
        new(new FakeNetiqServerCatalog(new SentinelServer { Name = "S1", BaseUrl = "https://x", Username = "u", Password = "p" }),
            new FakeClient(found), _hosts, _groups, new FakeSentinelStore(),
            _logs, new FakeCurrentUser(), _audit, TestPermissionStamps.Shared);

    private static NetiqSubnetGroupAssignment Skip(string cidr) => new() { Cidr = cidr, Mode = "skip" };

    private void AssertNothingWritten()
    {
        Assert.Empty(_hosts.GetAll());
        Assert.Empty(_groups.GetAll());
        Assert.Empty(_audit.Entries);
        Assert.Empty(_logs.Entries);
    }

    [Fact]
    public async Task 指派清單為空_400零寫入_同token補齊可再送()
    {
        var svc = Create(("A", "10.1.2.11"));
        var scan = await svc.ScanAsync("S1", "10.1.2", default);
        var request = new NetiqImportRequest { Token = scan.Token, SelectedIps = new() { "10.1.2.11" } };

        var ex = Assert.Throws<DomainException>(() => svc.Import(request));
        Assert.Equal("網段 10.1.2.0/24 沒有指定群組；不想分組請選「未分組」。", ex.Message);
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
        AssertNothingWritten();

        request.GroupAssignments = new() { Skip("10.1.2.0/24") };
        Assert.Equal(1, svc.Import(request).Added);
    }

    [Fact]
    public async Task 兩個網段只給一筆_400_新群組也不建立_同token補齊可再送()
    {
        var svc = Create(("A", "10.1.2.11"), ("B", "10.1.3.12"));
        var scan = await svc.ScanAsync("S1", "10.1", default);
        var request = new NetiqImportRequest
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.11", "10.1.3.12" },
            GroupAssignments = new() { new() { Cidr = "10.1.2.0/24", Mode = "new", NewGroupName = "新群組" } }
        };

        var ex = Assert.Throws<DomainException>(() => svc.Import(request));
        Assert.Contains("10.1.3.0/24", ex.Message);
        AssertNothingWritten();

        request.GroupAssignments.Add(Skip("10.1.3.0/24"));
        Assert.Equal(2, svc.Import(request).Added);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("foo")]
    public async Task Mode省略或不合法_400零寫入(string? mode)
    {
        var svc = Create(("A", "10.1.2.11"));
        var scan = await svc.ScanAsync("S1", "10.1.2", default);
        var assignment = mode == null
            ? new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24" }
            : new NetiqSubnetGroupAssignment { Cidr = "10.1.2.0/24", Mode = mode };

        var ex = Assert.Throws<DomainException>(() => svc.Import(new NetiqImportRequest
        {
            Token = scan.Token, SelectedIps = new() { "10.1.2.11" }, GroupAssignments = new() { assignment }
        }));

        Assert.Equal("網段 10.1.2.0/24 的群組指派方式不合法。", ex.Message);
        AssertNothingWritten();
    }

    [Fact]
    public async Task 孤兒加新主機_授權群組恰為新主機的群組()
    {
        var oldGroup = _groups.Upsert(new HostGroup { GroupName = "G_old" }).GroupId;
        var newGroup = _groups.Upsert(new HostGroup { GroupName = "G_new" }).GroupId;
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq",
            Active = false, OrphanedFromSentinel = "OLD", GroupIds = new() { oldGroup }
        });
        var svc = Create(("A", "10.1.2.11"), ("B", "10.1.3.12"));
        var scan = await svc.ScanAsync("S1", "10.1", default);

        var result = svc.Import(new NetiqImportRequest
        {
            Token = scan.Token,
            SelectedIps = new() { "10.1.2.11", "10.1.3.12" },
            GroupAssignments = new()
            {
                Skip("10.1.2.0/24"),
                new() { Cidr = "10.1.3.0/24", Mode = "existing", HostGroupId = newGroup }
            }
        });

        Assert.Equal(new[] { newGroup }, result.AssignedGroupIds);
        Assert.Equal(new[] { "G_new" }, result.AssignedGroupNames);
        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(2, result.GroupCount);
    }

    [Fact]
    public async Task 只有既有主機_指派skip_授權群組為空()
    {
        var oldGroup = _groups.Upsert(new HostGroup { GroupName = "G_old" }).GroupId;
        _hosts.Upsert(new WebHost { HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq", Active = true, GroupIds = new() { oldGroup } });
        var svc = Create(("A", "10.1.2.11"));
        var scan = await svc.ScanAsync("S1", "10.1.2", default);

        var result = svc.Import(new NetiqImportRequest
        {
            Token = scan.Token, SelectedIps = new() { "10.1.2.11" }, GroupAssignments = new() { Skip("10.1.2.0/24") }
        });

        Assert.Empty(result.AssignedGroupIds);
        Assert.Equal(1, result.GroupCount);
    }

    private void AddMergedPair()
    {
        var survivor = _hosts.Upsert(new WebHost { HostName = "SRV-KEEP", Active = true });
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq",
            Active = false, MergedInto = survivor.HostId, OrphanedFromSentinel = "OLD"
        });
    }

    [Fact]
    public async Task 已併入的主機_掃描標Merged_匯入忽略不啟用()
    {
        AddMergedPair();
        var svc = Create(("A", "10.1.2.11"), ("B", "10.1.2.12"));
        var scan = await svc.ScanAsync("S1", "10.1.2", default);

        var row = scan.Subnets.Single().Hosts.Single(h => h.IpAddress == "10.1.2.11");
        Assert.True(row.Merged);
        Assert.False(row.Exists);
        Assert.False(row.OrphanOverlap);
        Assert.Equal(0, scan.Subnets.Single().OrphanOverlapCount);

        var result = svc.Import(new NetiqImportRequest
        {
            Token = scan.Token, SelectedIps = new() { "10.1.2.11", "10.1.2.12" }, GroupAssignments = new() { Skip("10.1.2.0/24") }
        });

        Assert.False(_hosts.FindByName("10.1.2.11")!.Active);
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Revived);
    }

    /// <summary>匯入本來就會重新啟用停用中的主機；掃描結果要標出來，讓人在勾選前知道</summary>
    [Fact]
    public async Task 停用中的主機_掃描標Inactive_匯入照舊重新啟用()
    {
        _hosts.Upsert(new WebHost { HostName = "10.1.2.11", IpAddress = "10.1.2.11", Source = "netiq", Active = false });
        _hosts.Upsert(new WebHost { HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq", Active = true });
        var svc = Create(("A", "10.1.2.11"), ("B", "10.1.2.12"), ("C", "10.1.2.13"));
        var scan = await svc.ScanAsync("S1", "10.1.2", default);

        var rows = scan.Subnets.Single().Hosts.ToDictionary(h => h.IpAddress);
        Assert.True(rows["10.1.2.11"].Exists && rows["10.1.2.11"].Inactive);
        Assert.True(rows["10.1.2.12"].Exists && !rows["10.1.2.12"].Inactive);
        Assert.False(rows["10.1.2.13"].Inactive);

        svc.Import(new NetiqImportRequest
        {
            Token = scan.Token, SelectedIps = new() { "10.1.2.11" }, GroupAssignments = new() { Skip("10.1.2.0/24") }
        });

        Assert.True(_hosts.FindByName("10.1.2.11")!.Active);
    }

    [Fact]
    public async Task 孤兒與已併入的主機不標Inactive()
    {
        AddMergedPair();
        _hosts.Upsert(new WebHost { HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq", Active = false, OrphanedFromSentinel = "OLD" });
        var scan = await Create(("A", "10.1.2.11"), ("B", "10.1.2.12")).ScanAsync("S1", "10.1.2", default);

        Assert.DoesNotContain(scan.Subnets.Single().Hosts, h => h.Inactive);
    }

    [Fact]
    public async Task 全部勾選都是已併入_回請至少勾選一台()
    {
        AddMergedPair();
        var svc = Create(("A", "10.1.2.11"));
        var scan = await svc.ScanAsync("S1", "10.1.2", default);

        var ex = Assert.Throws<DomainException>(() => svc.Import(new NetiqImportRequest
        {
            Token = scan.Token, SelectedIps = new() { "10.1.2.11" }, GroupAssignments = new() { Skip("10.1.2.0/24") }
        }));

        Assert.Equal("請至少勾選一台主機。", ex.Message);
        Assert.Empty(_logs.Entries);
        Assert.False(_hosts.FindByName("10.1.2.11")!.Active);
    }
}
