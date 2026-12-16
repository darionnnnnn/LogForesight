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
    [InlineData("1\u00A0234 ms", "ms")]
    [InlineData("1\u202F234 ms", "ms")]
    [InlineData("-5 dBm", "dBm")]
    [InlineData("21 °C", "°C")]
    [InlineData("3 #", "#")]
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
    [InlineData("12:30 h")]
    [InlineData("1.5E+03 kbit/s")]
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

    [Fact]
    public void 故障時lastvalue為空_同步保留鏡像既有單位_有新單位時照常覆寫()
    {
        using var fx = new EfSqliteFixture();
        var store = new EfPrtgStore(fx.NewContext);
        var day = new DateTime(2026, 12, 15);
        store.UpsertSensors([Map("""{"objid":1,"parentid":10,"type":"T","lastvalue":"93 %"}""")!], day);
        store.UpsertSensors([Map("""{"objid":1,"parentid":10,"type":"T","lastvalue":""}""")!], day);
        using (var ctx = fx.NewContext()) Assert.Equal("%", ctx.PrtgSensors.Single(s => s.Objid == 1).Unit);

        store.UpsertSensors([Map("""{"objid":1,"parentid":10,"type":"T","lastvalue":"12 ms"}""")!], day);
        using (var ctx = fx.NewContext()) Assert.Equal("ms", ctx.PrtgSensors.Single(s => s.Objid == 1).Unit);

        // 型別變了又沒有新單位：舊單位屬於另一種量，不沿用
        store.UpsertSensors([Map("""{"objid":1,"parentid":10,"type":"T2","lastvalue":""}""")!], day);
        using (var ctx = fx.NewContext()) Assert.Null(ctx.PrtgSensors.Single(s => s.Objid == 1).Unit);
    }

    /// <summary>
    /// B2-5：鏡像單位只供匯出與容量估算呈現。Core 中讀 <c>.Unit</c> 的檔案限於下列白名單——
    /// 評估路徑（數值評估、規則評估、趨勢、管線）一旦讀單位就會紅，單位有值或全空不會改變評估結果。
    /// </summary>
    private static readonly HashSet<string> UnitReaders = new(StringComparer.Ordinal)
    {
        "Persistence/Sql/LfDbContext.cs",            // 欄位映射與長度
        "Persistence/Sql/EfPrtgStore.cs",            // 同步寫入、容量估算
        "Service/PrtgFetchService.cs",               // 同步回應大小估算
        "Service/PrtgProbeRunner.cs",                // 探測輸出各型別單位
        "Service/CalibrationService.cs",             // 校準匯出
        "Service/PrtgDiagnosticExportSource.cs"      // 診斷匯出
    };

    private static readonly System.Text.RegularExpressions.Regex UnitRead = new(@"\.Unit\b");

    internal static List<string> UnitReaderFiles(string coreRoot) =>
        Directory.EnumerateFiles(coreRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadLines(f).Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && UnitRead.IsMatch(l)))
            .Select(f => Path.GetRelativePath(coreRoot, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();

    [Fact]
    public void B2_5_讀鏡像單位的程式只在白名單內_評估路徑不讀單位()
    {
        var coreRoot = Path.Combine(RepoRoot(), "LogForesight.Core");
        var readers = UnitReaderFiles(coreRoot);
        Assert.Contains("Service/CalibrationService.cs", readers);   // 判準掃得到真實讀取點
        Assert.Empty(readers.Where(f => !UnitReaders.Contains(f)));
        Assert.Matches(UnitRead, "var u = sensor.Unit;");
        Assert.DoesNotMatch(UnitRead, "var u = sensor.Units;");
    }
}
