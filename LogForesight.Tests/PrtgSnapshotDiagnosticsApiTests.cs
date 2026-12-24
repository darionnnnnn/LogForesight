using LogForesight.Web.Auth;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Filters;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

public sealed class PrtgSnapshotDiagnosticsApiTests
{

    [Fact]
    public void 診斷API只允許Maintain()
    {
        var permission = Assert.Single(typeof(PrtgSnapshotDiagnosticsController)
            .GetCustomAttributes(typeof(PermissionAttribute), inherit: false)
            .Cast<PermissionAttribute>());
        Assert.Equal(new[] { Capability.Maintain }, (Capability[])permission.Arguments![0]!);
    }

    [Theory]
    [InlineData(PrtgSnapshotHourState.Healthy, "healthy")]
    [InlineData(PrtgSnapshotHourState.OkCovered, "ok-covered")]
    [InlineData(PrtgSnapshotHourState.NoTargets, "no-targets")]
    [InlineData(PrtgSnapshotHourState.Unknown, "unknown")]
    public void API狀態字串對應(PrtgSnapshotHourState state, string expected)
    {
        Assert.Equal(expected, PrtgSnapshotDiagnosticsController.StateName(state));
    }

    [Fact]
    public void B1_9_逐小時診斷帶出失敗原因與重試成功次數_依固定順序_只含快照失敗原因碼()
    {
        var codes = new Dictionary<string, int>
        {
            [PrtgSnapshotFailureReasons.ConnectRetriedOk] = 3,
            [PrtgSnapshotFailureReasons.ConnectTimeout] = 2,
            [PrtgSnapshotSkipReasonCodes.StructureSyncActive] = 1,   // 跳過原因已在 reasons 顯示，不重複
            [PrtgSnapshotFailureReasons.HttpStatus] = 0
        };

        var failures = PrtgSnapshotDiagnosticsController.FailureCounts(codes);

        Assert.Equal(new[]
        {
            new PrtgSnapshotFailureCountDto(PrtgSnapshotFailureReasons.ConnectTimeout, "與 PRTG 建立連線逾時", 2),
            new PrtgSnapshotFailureCountDto(PrtgSnapshotFailureReasons.ConnectRetriedOk, "建立連線逾時、重試成功", 3)
        }, failures);
        Assert.Empty(PrtgSnapshotDiagnosticsController.FailureCounts(new Dictionary<string, int>()));
    }

    [Fact]
    public void 封存端點_要求Maintain與ViewAll且是POST()
    {
        var method = typeof(PrtgSnapshotDiagnosticsController).GetMethod(nameof(PrtgSnapshotDiagnosticsController.ArchiveJournal))!;
        Assert.NotNull(method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), false).SingleOrDefault());
        Assert.Equal("archive-journal", ((Microsoft.AspNetCore.Mvc.HttpPostAttribute)method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), false)[0]).Template);
        // Maintain 由類別層級的 [Permission] 提供（診斷 API 只允許 Maintain），端點另加 ViewAll
        var permission = Assert.Single(typeof(PrtgSnapshotDiagnosticsController).GetCustomAttributes(typeof(PermissionAttribute), false).Cast<PermissionAttribute>());
        Assert.Equal(new[] { Capability.Maintain }, (Capability[])permission.Arguments![0]!);
        Assert.Single(method.GetCustomAttributes(typeof(RequireViewAllAttribute), false));
    }

    [Theory]
    [InlineData("snapshotStateLabels")]
    [InlineData("snapshotNextSteps")]
    public void F89_維護頁標籤表的鍵與API狀態字串完全相同(string table)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var js = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Web", "wwwroot", "js", "pages", "prtg-admin.js"));
        var body = System.Text.RegularExpressions.Regex.Match(js, $@"const {table} = \{{(.*?)\n\}};",
            System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;
        var keys = System.Text.RegularExpressions.Regex.Matches(body, @"(?m)^\s*'?([a-z][a-z-]*)'?\s*:")
            .Select(m => m.Groups[1].Value).ToList();

        var states = Enum.GetValues<PrtgSnapshotHourState>().Select(PrtgSnapshotDiagnosticsController.StateName).ToList();

        Assert.Equal(states.Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 診斷API對外狀態字串包含stopped()
    {
        Assert.Equal("stopped", PrtgSnapshotDiagnosticsController.StateName(PrtgSnapshotHourState.Stopped));
    }
}
