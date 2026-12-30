using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// NetIQ 主機清單維護（docs/archive/HISTORY.md 決策 A、IP 衝突軟處理）。
/// </summary>
public class NetiqHostServiceTests
{
    private readonly FakeHostStore _hosts = new();
    private readonly FakeNetiqServerCatalog _servers = new("SENTINEL-A", "SENTINEL-B");

    /// <summary>記錄「重算今天的 PRTG 對應」被叫了幾次（docs/PRTG-SPEC.md §4）。</summary>
    private sealed class CountingMapRefresher : LogForesight.Web.Services.IPrtgHostMapRefresher
    {
        public int Calls { get; private set; }

        public string? TryApplyRuleUpgrade() => null;

        public string? TryRefreshToday()
        {
            Calls++;
            return null;
        }
    }

    private readonly CountingMapRefresher _mapRefresher = new();

    private NetiqHostService Create() =>
        new(_hosts, new FakeHostGroupStore(), new FakeUserStore(), _servers, new RecordingAuditService(), new UserDisplayNameService(new FakeSystemSettingsStore()), _mapRefresher, TestPermissionStamps.Shared);

    // ── 單筆登錄 ──────────────────────────────────────────────────────────────

    [Fact]
    public void AddHost_以IP為登錄名稱且來源標記為netiq()
    {
        var result = Create().AddHost(new AddNetiqHostRequest
        {
            IpAddress = "10.1.2.12",
            NetiqServer = "SENTINEL-A",
            RoleDesc = "OO部門資料庫"
        });

        Assert.Equal("10.1.2.12", result.HostName);
        Assert.Equal("10.1.2.12", result.IpAddress);
        Assert.Equal("netiq", result.Source);
        Assert.Equal("SENTINEL-A", result.NetiqServer);
    }

    [Fact]
    public void AddHost_IP格式不合法_擋下()
    {
        var ex = Assert.Throws<DomainException>(() =>
            Create().AddHost(new AddNetiqHostRequest { IpAddress = "SRV-01" }));

        Assert.Contains("SRV-01", ex.Message);
    }

    /// <summary>
    /// Sentinel 打錯字的後果是這台主機永遠不會被任何一輪查詢帶到——
    /// 擋在輸入端比事後查「為什麼這台沒資料」便宜得多。
    /// </summary>
    [Fact]
    public void AddHost_Sentinel不在設定名單中_擋下並列出可選值()
    {
        var ex = Assert.Throws<DomainException>(() =>
            Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12", NetiqServer = "SENTINEL-X" }));

        Assert.Contains("SENTINEL-A", ex.Message);
    }

    /// <summary>不填 Sentinel 是允許的：登錄的人未必知道主機在哪一台上，由批次自動確認</summary>
    [Fact]
    public void AddHost_未填Sentinel_登錄為待歸屬()
    {
        var result = Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12" });

        Assert.Null(result.NetiqServer);
        Assert.Single(NetiqHostList.PendingAssignment(_hosts.GetAll()));
    }

    /// <summary>
    /// **IP 重複不擋**（軟處理）：汰換交接期間新舊兩台短暫共用同一個 IP 紀錄是真實情境，
    /// 擋下來會逼使用者先破壞既有資料才能繼續。改由衝突佇列讓人處置。
    /// </summary>
    [Fact]
    public void AddHost_IP與既有主機重複_照樣登錄並成為衝突組()
    {
        var service = Create();
        _hosts.Upsert(new WebHost { HostName = "SRV-OLD", IpAddress = "10.1.2.12", Source = "netiq" });

        service.AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12", NetiqServer = "SENTINEL-A" });

        var overview = service.GetOverview();
        Assert.Equal(1, overview.IpConflictCount);
        Assert.Equal(2, overview.IpConflicts[0].Hosts.Count);
    }

    // ── 批次貼上 ──────────────────────────────────────────────────────────────

    [Fact]
    public void BulkAdd_逐行登錄_註解與空行略過()
    {
        var result = Create().BulkAddHosts(new BulkAddNetiqHostsRequest
        {
            NetiqServer = "SENTINEL-A",
            Lines = "# 機房 A\n10.1.2.12,DB 主機\n\n10.1.2.13\n"
        });

        Assert.Equal(2, result.AddedCount);
        Assert.Empty(result.Skipped);
        Assert.Equal("DB 主機", _hosts.FindByName("10.1.2.12")!.RoleDesc);
    }

    /// <summary>不合法的行不擋下整批（沿用 txt 清單「警告並略過」語意），但要說得出是哪一行、為什麼</summary>
    [Fact]
    public void BulkAdd_不合法的行_略過並回報行號與原因()
    {
        var result = Create().BulkAddHosts(new BulkAddNetiqHostsRequest
        {
            NetiqServer = "SENTINEL-A",
            Lines = "10.1.2.12\nSRV-01\n10.1.2.13"
        });

        Assert.Equal(2, result.AddedCount);
        var skipped = Assert.Single(result.Skipped);
        Assert.Equal(2, skipped.LineNumber);
        Assert.Contains("SRV-01", skipped.Reason);
    }

    [Fact]
    public void BulkAdd_同一批內重複IP_只登錄一次並回報()
    {
        var result = Create().BulkAddHosts(new BulkAddNetiqHostsRequest
        {
            NetiqServer = "SENTINEL-A",
            Lines = "10.1.2.12\n10.1.2.12"
        });

        Assert.Equal(1, result.AddedCount);
        Assert.Single(result.Skipped);
    }

    /// <summary>重貼一次清單不該把已經填好的角色描述洗掉</summary>
    [Fact]
    public void BulkAdd_既有主機且該行未帶描述_保留原描述()
    {
        var service = Create();
        service.BulkAddHosts(new BulkAddNetiqHostsRequest
        {
            NetiqServer = "SENTINEL-A",
            Lines = "10.1.2.12,DB 主機"
        });

        var result = service.BulkAddHosts(new BulkAddNetiqHostsRequest
        {
            NetiqServer = "SENTINEL-A",
            Lines = "10.1.2.12"
        });

        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal("DB 主機", _hosts.FindByName("10.1.2.12")!.RoleDesc);
    }

    [Fact]
    public void BulkAdd_Sentinel不在名單中_整批擋下()
    {
        Assert.Throws<DomainException>(() => Create().BulkAddHosts(new BulkAddNetiqHostsRequest
        {
            NetiqServer = "SENTINEL-X",
            Lines = "10.1.2.12"
        }));

        Assert.Empty(_hosts.GetAll());
    }

    // ── 批次貼上：不蓋掉既有資料 ──────────────────────────────────────────────

    private BulkAddResultDto Paste(string lines, string os = "windows", string? tier = null) =>
        Create().BulkAddHosts(new BulkAddNetiqHostsRequest { NetiqServer = "SENTINEL-A", Os = os, Tier = tier, Lines = lines });

    private WebHost Seed(string ip, bool active = true, string os = "windows", long? mergedInto = null) =>
        _hosts.Upsert(new WebHost { HostName = ip, IpAddress = ip, Source = "netiq", Os = os, Active = active, MergedInto = mergedInto });

    [Fact]
    public void BulkAdd_既有主機的作業系統與分級沿用原值()
    {
        var seeded = Seed("10.1.2.12", os: "linux");
        seeded.Tier = WebHost.TierCore;
        _hosts.Upsert(seeded);

        Paste("10.1.2.12", os: "windows", tier: WebHost.TierTest);

        var host = _hosts.FindByName("10.1.2.12")!;
        Assert.Equal("linux", host.Os);
        Assert.Equal(WebHost.TierCore, host.Tier);
    }

    [Fact]
    public void BulkAdd_新主機照下拉的作業系統與分級()
    {
        Paste("10.1.2.13", os: "linux", tier: WebHost.TierTest);

        var host = _hosts.FindByName("10.1.2.13")!;
        Assert.Equal("linux", host.Os);
        Assert.Equal(WebHost.TierTest, host.Tier);
    }

    [Fact]
    public void BulkAdd_停用主機重貼_啟用並列入Reactivated()
    {
        Seed("10.1.2.12", active: false);

        var result = Paste("10.1.2.12\n10.1.2.13");

        Assert.True(_hosts.FindByName("10.1.2.12")!.Active);
        Assert.Equal(new[] { "10.1.2.12" }, result.Reactivated);
    }

    [Fact]
    public void BulkAdd_啟用中的主機重貼_Reactivated為空()
    {
        Seed("10.1.2.12");

        Assert.Empty(Paste("10.1.2.12").Reactivated);
    }

    [Fact]
    public void BulkAdd_已併入的主機_略過並說出存活主機_不啟用()
    {
        var last = _hosts.Upsert(new WebHost { HostName = "SRV-KEEP", Active = true });
        var middle = _hosts.Upsert(new WebHost { HostName = "SRV-MID", Active = false, MergedInto = last.HostId });
        Seed("10.1.2.12", active: false, mergedInto: middle.HostId);

        var result = Paste("10.1.2.12");

        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("這台已併入「SRV-KEEP」；要分開使用請先在主機清單解除合併", skipped.Reason);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Empty(result.Reactivated);
        Assert.False(_hosts.FindByName("10.1.2.12")!.Active);
    }

    // ── 停用／啟用與佇列 ─────────────────────────────────────────────────────

    [Fact]
    public void SetActive_停用後不再列入輪巡_但主機仍在()
    {
        var service = Create();
        var host = service.AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12", NetiqServer = "SENTINEL-A" });

        service.SetActive(host.HostId, false);

        Assert.Empty(NetiqHostList.Pollable(_hosts.GetAll()));
        Assert.Single(_hosts.GetAll());
    }

    [Fact]
    public void GetOverview_未分組主機列入待辦()
    {
        var service = Create();
        service.AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12", NetiqServer = "SENTINEL-A" });

        Assert.Equal(1, service.GetOverview().UngroupedCount);
    }

    [Fact]
    public void GetOverview_衝突組標示出實際被輪巡的那台()
    {
        var service = Create();
        service.AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12", NetiqServer = "SENTINEL-A" });
        _hosts.Upsert(new WebHost { HostName = "SRV-DUP", IpAddress = "10.1.2.12", Source = "netiq" });

        var group = service.GetOverview().IpConflicts[0];

        Assert.True(group.Hosts[0].IsPolled);
        Assert.False(group.Hosts[1].IsPolled);
    }

    // FakeNetiqServerCatalog 已搬到 TestDoubles\NetiqFakes.cs（HostAdminServiceTests／
    // NetiqLifecycleTests／SentinelEventFetchServiceTests 都要共用，搬出去後不再需要
    // NetiqHostServiceTests.FakeNetiqServerCatalog 這種跨類別限定名稱）。

    /// <summary>
    /// 停用／啟用會改變主機是否參與 PRTG 對應，今天那筆要跟著變（docs/PRTG-SPEC.md §4）。
    /// 不重算的話要等到隔天夜間批次，而畫面上完全沒有跡象。
    /// </summary>
    [Fact]
    public void SetActive_會重算今日PRTG對應()
    {
        var service = Create();
        var host = service.AddHost(new AddNetiqHostRequest
        {
            IpAddress = "10.1.2.77",
            NetiqServer = "SENTINEL-A",
            RoleDesc = "測試"
        });
        var before = _mapRefresher.Calls;

        service.SetActive(host.HostId, active: false);

        Assert.Equal(before + 1, _mapRefresher.Calls);
    }

    // ── 既有主機重登與停用：未提供欄位沿用既有值（F4 契約 1、2） ─────────────

    /// <summary>單筆登錄省略 Sentinel 與角色描述＝沿用既有值（比照批次登錄的 ?? existing 寫法）。</summary>
    [Fact]
    public void AddHost_既有主機未帶Sentinel與描述_沿用既有值()
    {
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq",
            SentinelId = 5, NetiqServer = "SENTINEL-A", RoleDesc = "DB"
        });

        Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12" });

        var host = _hosts.FindByName("10.1.2.12")!;
        Assert.Equal(5, host.SentinelId);
        Assert.Equal("SENTINEL-A", host.NetiqServer);
        Assert.Equal("DB", host.RoleDesc);
    }

    /// <summary>明確提供的新值照樣覆寫，沿用只發生在省略時。</summary>
    [Fact]
    public void AddHost_既有主機明確提供新值_覆寫既有值()
    {
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq",
            SentinelId = 5, NetiqServer = "SENTINEL-A", RoleDesc = "DB"
        });

        Create().AddHost(new AddNetiqHostRequest
        {
            IpAddress = "10.1.2.12", NetiqServer = "SENTINEL-B", RoleDesc = "FS"
        });

        var host = _hosts.FindByName("10.1.2.12")!;
        Assert.Equal(_servers.GetServer("SENTINEL-B")!.Id, host.SentinelId);
        Assert.Equal("SENTINEL-B", host.NetiqServer);
        Assert.Equal("FS", host.RoleDesc);
    }

    /// <summary>作業系統與分級只給新主機，與批次登錄同一原則。</summary>
    [Fact]
    public void AddHost_既有主機的作業系統與分級沿用原值_停用的重新啟用()
    {
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq", Os = "linux", Tier = WebHost.TierCore, Active = false
        });

        Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12", Os = "windows", Tier = WebHost.TierStandard });

        var host = _hosts.FindByName("10.1.2.12")!;
        Assert.Equal("linux", host.Os);
        Assert.Equal(WebHost.TierCore, host.Tier);
        Assert.True(host.Active);
    }

    [Fact]
    public void AddHost_新主機照送來的作業系統與分級()
    {
        Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.13", Os = "linux", Tier = WebHost.TierCore });

        var host = _hosts.FindByName("10.1.2.13")!;
        Assert.Equal("linux", host.Os);
        Assert.Equal(WebHost.TierCore, host.Tier);
    }

    [Fact]
    public void AddHost_已併入的主機_擋下並說出存活主機()
    {
        var keep = _hosts.Upsert(new WebHost { HostName = "SRV-KEEP", Active = true });
        Seed("10.1.2.12", active: false, mergedInto: keep.HostId);

        var ex = Assert.Throws<DomainException>(() => Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.1.2.12" }));

        Assert.Equal("這台已併入「SRV-KEEP」；要分開使用請先在主機清單解除合併。", ex.Message);
        Assert.False(_hosts.FindByName("10.1.2.12")!.Active);
    }

    /// <summary>停用不得清掉孤兒標記（SetActive 只複製既有物件、不重建）。</summary>
    [Fact]
    public void SetActive_停用孤兒主機_保留OrphanedFromSentinel()
    {
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq",
            Active = true, OrphanedFromSentinel = "SENTINEL-OLD"
        });
        var hostId = _hosts.FindByName("10.1.2.12")!.HostId;

        Create().SetActive(hostId, active: false);

        var host = _hosts.FindByName("10.1.2.12")!;
        Assert.False(host.Active);
        Assert.Equal("SENTINEL-OLD", host.OrphanedFromSentinel);
    }

    /// <summary>人工重新啟用孤兒主機時清除標記（既定設計，見 SetActive 的 XML 註解）。</summary>
    [Fact]
    public void SetActive_重新啟用孤兒主機_清除OrphanedFromSentinel()
    {
        _hosts.Upsert(new WebHost
        {
            HostName = "10.1.2.12", IpAddress = "10.1.2.12", Source = "netiq",
            Active = false, OrphanedFromSentinel = "SENTINEL-OLD"
        });
        var hostId = _hosts.FindByName("10.1.2.12")!.HostId;

        Create().SetActive(hostId, active: true);

        var host = _hosts.FindByName("10.1.2.12")!;
        Assert.True(host.Active);
        Assert.Null(host.OrphanedFromSentinel);
    }

    // ── 與別人同時寫入 ────────────────────────────────────────────────────────

    [Fact]
    public void SetActive_只改啟用狀態_寫入前一刻別人改的內容留著()
    {
        var id = _hosts.Upsert(new WebHost { HostName = "10.0.0.1", RoleDesc = "原", Active = true }).HostId;
        _hosts.ReadsReturnCopies = true;
        _hosts.BeforeNextMutate = list => list[0].RoleDesc = "別人剛改";

        Create().SetActive(id, active: false);

        var host = Assert.Single(_hosts.GetAll());
        Assert.Equal("別人剛改", host.RoleDesc);
        Assert.False(host.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 登錄撞到別人剛建立的主機_算更新_群組負責人描述與OS分級留著(bool bulk)
    {
        _hosts.BeforeNextMutate = list => list.Add(new WebHost
        {
            HostId = 50, HostName = "10.0.0.1", IpAddress = "10.0.0.1", RoleDesc = "先到",
            GroupIds = new() { 7 }, OwnerUserIds = new() { 3 }, Os = "linux", Tier = "core"
        });

        if (bulk)
        {
            var result = Create().BulkAddHosts(new BulkAddNetiqHostsRequest { Lines = "10.0.0.1", Os = "windows" });
            Assert.Equal((0, 1), (result.AddedCount, result.UpdatedCount));
        }
        else Create().AddHost(new AddNetiqHostRequest { IpAddress = "10.0.0.1", Os = "windows" });

        Assert.Null(_hosts.BeforeNextMutate);
        var kept = Assert.Single(_hosts.GetAll());
        Assert.Equal("先到", kept.RoleDesc);
        Assert.Equal(new long[] { 7 }, kept.GroupIds);
        Assert.Equal(new long[] { 3 }, kept.OwnerUserIds);
        Assert.Equal(("linux", "core"), (kept.Os, kept.Tier));
    }
}
