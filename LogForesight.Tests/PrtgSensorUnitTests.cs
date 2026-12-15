using System.Reflection;
using System.Text.Json;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

/// <summary>感測器單位取自 lastvalue 的格式化字串（第 85 輪 B2）。</summary>
public sealed class PrtgSensorUnitTests
{
    [Theory]
    [InlineData("92 %", "%")]
    [InlineData("12 kbit/s", "kbit/s")]
    [InlineData("<1 ms", "ms")]
    [InlineData("1,234 msec", "msec")]
    public void B2_1_格式化字串取單位(string lastValue, string unit) =>
        Assert.Equal(unit, PrtgJson.UnitFromLastValue(lastValue));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-")]
    [InlineData("42")]
    [InlineData("OK")]
    [InlineData("No data")]
    public void B2_2_空白無單位純文字_單位為空不擲例外(string? lastValue) =>
        Assert.Null(PrtgJson.UnitFromLastValue(lastValue));

    private static PrtgSensorRow? Map(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return PrtgFetchService.MapSensorRow(doc.RootElement, new HashSet<long> { 10 }, new DateTime(2026, 12, 15));
    }

    [Fact]
    public void 同步映射_沒有unit欄時單位取自lastvalue_有lastvalue單位時優先於unit欄()
    {
        Assert.Equal("%", Map("""{"objid":1,"parentid":10,"type":"SNMP CPU Load","lastvalue":"35 %"}""")!.Unit);
        Assert.Equal("ms", Map("""{"objid":1,"parentid":10,"type":"Ping","lastvalue":"12 ms","unit":"x"}""")!.Unit);
        Assert.Equal("MB", Map("""{"objid":1,"parentid":10,"type":"T","lastvalue":"OK","unit":"MB"}""")!.Unit);
        Assert.Null(Map("""{"objid":1,"parentid":10,"type":"T","lastvalue":"","unit":" "}""")!.Unit);
    }

    [Fact]
    public void B2_3_超過欄位長度的單位_同步寫入時截斷不擲例外()
    {
        var longUnit = new string('u', 200);
        var row = Map($$"""{"objid":1,"parentid":10,"type":"T","lastvalue":"5 {{longUnit}}"}""");
        Assert.Equal(200, row!.Unit!.Length);

        using var fx = new EfSqliteFixture();
        var store = new EfPrtgStore(fx.NewContext);
        store.UpsertSensors([row], new DateTime(2026, 12, 15));
        using var ctx = fx.NewContext();
        Assert.Equal(64, ctx.PrtgSensors.Single(s => s.Objid == 1).Unit!.Length);
    }

    [Fact]
    public void B2_5_單位擷取全專案只剩一份_評估不讀鏡像單位()
    {
        var core = typeof(PrtgJson).Assembly;
        var extractors = core.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.Name.Contains("UnitFromLastValue", StringComparison.Ordinal))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .ToList();
        Assert.Equal(["PrtgJson.UnitFromLastValue"], extractors);

        // 數值評估的單位可判只看型別語意對照：評估入口的原始碼不得讀鏡像的 Unit
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "LogForesight.Core", "Service", "PrtgValueAssessment.cs"));
        Assert.DoesNotContain(".Unit", source, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.slnx")) && !Directory.Exists(Path.Combine(dir.FullName, "LogForesight.Core")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
