using System.Text.Json;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Tests.Scenarios;
using LogForesight.Web.Auth;
using LogForesight.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 81 輪批次 U 的整站情境：以空資料庫起站台，就緒卡八項的初始狀態、健康整體狀態與初始設定精靈的步驟對得上。
/// 站台設定走行程層級環境變數，所以與其他整站測試共用不並行的 <c>NLogGlobalConfig</c> 集合。
/// </summary>
[Collection("NLogGlobalConfig")]
public class DispatchReadinessSiteTests
{
    [Fact]
    public void 空資料庫_就緒卡的初始狀態_與精靈的步驟對得上()
    {
        using var site = new ScenarioSite();
        var readiness = site.Get<DispatchReadinessService>();
        using var scope = site.Services.CreateScope();
        var setup = scope.ServiceProvider.GetRequiredService<SetupReadinessService>();

        var initial = readiness.Evaluate();
        var wizard = setup.GetStatus().Steps.ToDictionary(s => s.Id);

        // 郵件通知預設關閉：只有六項，兩個 email 項不列入
        Assert.False(initial.MailChecked);
        Assert.Equal(new[] { "host-no-group", "host-group-no-pool", "no-pool", "auto-dispatch-off", "ai-window", "schedule-off" },
            initial.Items.Select(i => i.Id));
        var byId = initial.Items.ToDictionary(i => i.Id);
        Assert.True(byId["host-no-group"].Passed);                 // 沒有主機：沒有東西受影響
        Assert.True(byId["host-group-no-pool"].Skipped);           // 派工池沒人：無法判定，真正的原因在 no-pool
        Assert.False(byId["no-pool"].Passed);
        Assert.False(byId["auto-dispatch-off"].Passed);            // 開關預設關
        Assert.True(byId["ai-window"].Passed);                     // 出廠 AI 窗口 00:00–23:59
        Assert.False(byId["schedule-off"].Passed);                 // 排程預設未啟用
        Assert.Equal(3, initial.FailedCount);

        // 與精靈對得上：排程步驟與「排程已啟用」是同一件事；群組授權步驟未完成時派工池也還沒有
        Assert.False(wizard["schedule"].Done);
        Assert.False(wizard["groups"].Done);
        Assert.False(wizard["dept-groups"].Done);

        // 健康整體狀態：自動派工沒開時，開關本身、排程啟用與派工池相關項目都只在卡片上列出，不併入整體狀態
        var detail = site.Get<HealthService>().GetDetail();
        Assert.Equal("ok", detail.Status);
        Assert.DoesNotContain(detail.StatusReasons, r => r.Key == HealthAttentionKeys.DispatchReadiness);
        Assert.Equal(3, detail.DispatchReadiness!.FailedCount);
    }

    [Fact]
    public void 依序補齊後_就緒卡逐項轉綠_精靈排程步驟同步完成()
    {
        using var site = new ScenarioSite();
        var readiness = site.Get<DispatchReadinessService>();
        using var scope = site.Services.CreateScope();
        var setup = scope.ServiceProvider.GetRequiredService<SetupReadinessService>();

        // 啟用排程並設定執行窗口：就緒卡的排程項與精靈的排程步驟一起轉為完成
        site.Get<ScheduleOptionsStore>().Update(o =>
        {
            o.Enabled = true;
            o.Windows = new List<ScheduleWindow> { new() { Start = "01:00", End = "05:00" } };
        });
        Assert.True(readiness.Evaluate().Items.Single(i => i.Id == "schedule-off").Passed);
        Assert.True(setup.GetStatus().Steps.Single(s => s.Id == "schedule").Done);

        // 開自動派工、建派工池與成員、授權主機群組：全部通過
        site.Get<ISystemSettingsStore>().Update(s => s.AutoDispatchEnabled = true);
        var groups = site.Get<IUserGroupStore>();
        var pool = groups.Upsert(new UserGroup { GroupName = "維運池", Role = UserRole.User, Active = true, DispatchPool = true });
        site.Get<IUserStore>().Upsert(new WebUser { Account = "handler", GroupIds = new List<long> { pool.GroupId } });
        var room = site.Get<IHostGroupStore>().Upsert(new HostGroup { GroupName = "機房" });
        site.Get<IHostStore>().Upsert(new WebHost { HostName = "HOST-1", GroupIds = new List<long> { room.GroupId } });
        site.Get<IGroupAccessStore>().SetForUserGroup(pool.GroupId, new[] { room.GroupId });

        var ready = readiness.Evaluate();
        Assert.Equal(0, ready.FailedCount);
        Assert.False(ready.Items.Single(i => i.Id == "host-group-no-pool").Skipped);
        Assert.DoesNotContain(site.Get<HealthService>().GetDetail().StatusReasons, r => r.Key == HealthAttentionKeys.DispatchReadiness);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F89_派工池相關項目只在自動派工開啟時進健康原因(bool autoDispatch)
    {
        using var site = new ScenarioSite();
        site.Get<ISystemSettingsStore>().Update(s => s.AutoDispatchEnabled = autoDispatch);
        var room = site.Get<IHostGroupStore>().Upsert(new HostGroup { GroupName = "機房" });
        site.Get<IHostStore>().Upsert(new WebHost { HostName = "HOST-1", GroupIds = new List<long> { room.GroupId } });
        site.Get<IHostStore>().Upsert(new WebHost { HostName = "HOST-LOOSE" });

        var detail = site.Get<HealthService>().GetDetail();
        var reasons = detail.StatusReasons.Where(r => r.Key == HealthAttentionKeys.DispatchReadiness).Select(r => r.Text).ToList();

        var failed = detail.DispatchReadiness!.Items.Where(i => !i.Passed).Select(i => i.Id).ToList();
        Assert.Contains("host-no-group", failed);
        Assert.Contains("no-pool", failed);
        Assert.True(reasons.Count == (autoDispatch ? 2 : 0), string.Join("｜", reasons) + "／不通過：" + string.Join(",", failed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F89_四個派工池項目跟著自動派工開關_管理員email不受影響(bool autoDispatch)
    {
        using var site = new ScenarioSite();
        site.Get<ISystemSettingsStore>().Update(s => { s.AutoDispatchEnabled = autoDispatch; s.MailEnabled = true; });
        // 派工池有人（沒有 email），機房群組有主機但沒授權給派工池：這兩項才會真的判定，不是略過
        var pool = site.Get<IUserGroupStore>().Upsert(new UserGroup { GroupName = "維運池", Role = UserRole.User, Active = true, DispatchPool = true });
        site.Get<IUserStore>().Upsert(new WebUser { Account = "handler", GroupIds = new List<long> { pool.GroupId } });
        var room = site.Get<IHostGroupStore>().Upsert(new HostGroup { GroupName = "機房" });
        site.Get<IHostStore>().Upsert(new WebHost { HostName = "HOST-1", GroupIds = new List<long> { room.GroupId } });

        var items = site.Get<DispatchReadinessService>().Evaluate().Items.ToDictionary(i => i.Id);

        foreach (var id in new[] { "host-no-group", "host-group-no-pool", "no-pool", "pool-no-email" })
            Assert.True(items[id].AffectsHealth == autoDispatch, id);
        foreach (var id in new[] { "host-group-no-pool", "pool-no-email" })
            Assert.True(!items[id].Passed && !items[id].Skipped, id);
        Assert.True(items["admin-no-email"].AffectsHealth);
    }

    [Fact]
    public void F89_自動派工關閉但管理員沒有email_仍進健康原因()
    {
        using var site = new ScenarioSite();
        site.Get<ISystemSettingsStore>().Update(s => { s.AutoDispatchEnabled = false; s.MailEnabled = true; });
        var admin = site.Get<IUserGroupStore>().Upsert(new UserGroup { GroupName = "管理員", Role = UserRole.Admin, Active = true });
        site.Get<IUserStore>().Upsert(new WebUser { Account = "boss", GroupIds = new List<long> { admin.GroupId } });

        var reasons = site.Get<HealthService>().GetDetail().StatusReasons
            .Where(r => r.Key == HealthAttentionKeys.DispatchReadiness).Select(r => r.Text).ToList();

        var reason = Assert.Single(reasons);
        Assert.Contains("email", reason);
    }

    [Fact]
    public void F89_健康服務與執行總表都接上Security判定()
    {
        using var site = new ScenarioSite();
        using var scope = site.Services.CreateScope();
        static object? Field(object target) => target.GetType()
            .GetField("_securityLog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(target);

        var check = site.Get<LocalSecurityLogCheck>();

        Assert.Same(check, Field(site.Get<HealthService>()));
        Assert.Same(check, Field(scope.ServiceProvider.GetRequiredService<RunMonitorService>()));
    }

    [Fact]
    public async Task 群組預覽端點_管理員可呼叫且回傳摘要()
    {
        using var site = new ScenarioSite();
        var groups = site.Get<IUserGroupStore>();
        var admin = groups.Upsert(new UserGroup { GroupName = "管理員", Role = UserRole.Admin, Active = true });
        var dept = groups.Upsert(new UserGroup { GroupName = "部門", Role = UserRole.User, Active = true, DispatchPool = true });
        site.Get<IUserStore>().Upsert(new WebUser { Account = "boss", GroupIds = new List<long> { admin.GroupId } });
        site.Get<IUserStore>().Upsert(new WebUser { Account = "plain", GroupIds = new List<long> { dept.GroupId } });
        Assert.True(await site.LoginAsync("boss"));
        Assert.True(await site.LoginAsync("plain"));

        var ok = await site.SendAsync("boss", HttpMethod.Get, $"api/admin/users/group-preview?groupIds={dept.GroupId}&active=true");
        var denied = await site.SendAsync("plain", HttpMethod.Get, $"api/admin/users/group-preview?groupIds={dept.GroupId}");

        Assert.Equal(200, ok.StatusCode);
        using var doc = JsonDocument.Parse(ok.Body!);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("inPool").GetBoolean());
        Assert.True(data.GetProperty("canHandle").GetBoolean());
        Assert.Equal(403, denied.StatusCode);
    }
}
