using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 防止簡體字混進 Web 介面文字（docs 需求：台灣繁體中文＋資訊業慣用詞）。
/// 掃 Views 的 .cshtml 與 wwwroot/js 的 .js——這些是使用者看得到的文字來源。
/// AI 動態產出（history.txt）不在此列，那是資料不是原始碼，用詞由 prompt 規範（PromptGuidelines）。
///
/// 字集只收「繁簡字形不同、不可能出現在正確繁體中文裡」的高信心簡體字，避免誤判繁簡同形字。
/// </summary>
public class LocalizationLintTests
{
    // 高信心簡體字（各自的繁體寫法不同，正確繁體文字不會用到這些字形）
    private const string SimplifiedChars =
        "网络软盘数据认户务显删执录设备终权风险规则页节线关过这时说现见观门问间" +
        "单双变书车标导统计让证识语讯论测级检处应资编缓缩属击图题样别类脑两协华觉齐";

    [Fact]
    public void Web介面文字不得含簡體字()
    {
        var webRoot = Path.Combine(FindRepoRoot(), "LogForesight.Web");
        var charset = SimplifiedChars.ToHashSet();

        var files = Directory.EnumerateFiles(Path.Combine(webRoot, "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(webRoot, "wwwroot", "js"), "*.js", SearchOption.AllDirectories));

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var bad = lines[i].Where(charset.Contains).Distinct().ToArray();
                if (bad.Length > 0)
                {
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1} 含簡體字 [{new string(bad)}]：{lines[i].Trim()}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "發現簡體字，請改用台灣繁體：\n" + string.Join("\n", offenders));
    }

    /// <summary>不該出現在任何使用者看得到的字串裡的詞（畫面與後端訊息都掃）</summary>
    private static readonly Regex BannedEverywhere = new("探活|冪等|落地|他名下", RegexOptions.Compiled);

    /// <summary>
    /// 只掃畫面（Views 與 wwwroot/js）的英文工程詞：後端的記錄訊息與 AI 提示詞仍用得到。
    /// 前後的排除字元用來跳過識別字、屬性存取與插值佔位（`day.findings`、`{Fallback}`）。
    /// </summary>
    private static readonly Regex BannedOnScreen = new(
        @"(?<![\w.{$/\-])(finding|fallback|seed)(?![\w}\-])", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ECMAScript);

    [Fact]
    public void 使用者看得到的字串不得含工程用語()
    {
        var root = FindRepoRoot();
        var web = Path.Combine(root, "LogForesight.Web");
        var offenders = new List<string>();

        void Check(string file, int line, string text, bool onScreen)
        {
            var hit = BannedEverywhere.Match(text);
            if (!hit.Success && onScreen) hit = BannedOnScreen.Match(text);
            if (hit.Success) offenders.Add($"{Path.GetRelativePath(root, file)}:{line} 含「{hit.Value}」：{text.Trim()}");
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "Views"), "*.cshtml", SearchOption.AllDirectories))
        {
            // Razor 與 HTML 註解不會到畫面上：換成同樣行數的空白
            var text = Regex.Replace(File.ReadAllText(file), @"@\*.*?\*@|<!--.*?-->",
                m => new string('\n', m.Value.Count(c => c == '\n')), RegexOptions.Singleline);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++) Check(file, i + 1, lines[i], onScreen: true);
        }

        // 操作說明書（使用者版與 AI 版）也是使用者看得到的字：同一份禁用詞
        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "HelpContent"), "*.md"))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++) Check(file, i + 1, lines[i], onScreen: false);
        }

        var sources = Directory.EnumerateFiles(Path.Combine(web, "wwwroot", "js"), "*.js", SearchOption.AllDirectories)
            .Concat(new[] { web, Path.Combine(root, "LogForesight.Core") }
                .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));
        foreach (var file in sources)
        {
            foreach (var (line, text) in HandlerFacingWordingUiTests.ExtractStringLiterals(File.ReadAllText(file)))
                Check(file, line, text, onScreen: file.EndsWith(".js", StringComparison.Ordinal));
        }

        Assert.True(offenders.Count == 0, "發現工程用語，請改白話（WEB-SPEC §8.6a）：\n" + string.Join("\n", offenders));
    }

    /// <summary>
    /// 已換掉名稱的畫面詞（WEB-SPEC §8.6a）。和 <see cref="BannedEverywhere"/> 分開：那一份掃全部 .cs 字串、
    /// 分不出記錄檔訊息，而這些詞在記錄檔、規格與內建規則內容裡仍是正確用法。
    /// 每個詞自帶一筆該抓到與一筆不該抓到的案例，清單與案例不會各改各的。
    /// </summary>
    private static readonly (string Pattern, string Hit, string Miss)[] RenamedTerms =
    {
        ("種子", "種子有新版", "內建規則有新版"),
        ("孤兒", "孤兒主機", "來源已移除的主機"),
        ("試點", "先找幾台試點", "先找幾台試用"),
        ("聚合欄", "聚合欄回填中", "統計欄位回填中"),
        ("涵蓋不完整", "涵蓋不完整", "資料不完整"),
        ("涵蓋率?缺口", "涵蓋缺口天數", "資料涵蓋率"),
        ("歷史資料(已)?覆蓋", "歷史資料已覆蓋 80%", "歷史值補足"),
        ("以統計模式照常執行", "分析仍以統計模式照常執行", "站台以統計模式運作"),
        ("只有管理者與負責人看得到", "未分組（只有管理者與負責人看得到）", "一般使用者看不到，負責人除外"),
        ("PRTG就緒度", "PRTG就緒度", "PRTG 資料就緒"),
        ("整體工作流", "整體工作流", "處理進度"),
        ("啟動精靈", "首次啟動精靈", "初始設定"),
        ("部分完成", "這次執行部分完成", "這次執行部分失敗"),
        ("批次程式", "請執行批次程式", "請到排程作業執行"),
        ("AI 分析中", "AI 分析中", "AI 待補"),
        ("統計模式（AI 未分析）", "統計模式（AI 未分析）", "站台以統計模式運作"),
        ("(只有|僅) ?admin ?(看得到|可見)", "未分組（僅 admin 可見）", "未分組時一般使用者看不到，負責人除外"),
        ("不處理（預設）", "不處理（預設）", "預設不處理"),
        ("映射", "主機或映射已變更", "主機或對應已變更"),
        ("可復活|、復活", "可復活 3 台", "站台重啟也不會復活"),
        ("暫停輪巡|恢復輪巡|可輪巡|會輪巡|被輪巡|due-date 輪巡", "這台主機不會被輪巡", "依序查詢每台主機"),
        ("(?<!靜音)暫停中?(的)?交辦單", "前 20 個問題的暫停交辦單張數", "靜音暫停的交辦單"),
        ("AI 降級|部分降級|、降級|降級待補", "AI 降級 3 筆", "RAID 降級"),
    };

    private static readonly Regex Renamed = new(
        string.Join("|", RenamedTerms.Select(t => t.Pattern)), RegexOptions.Compiled);

    /// <summary>字串會回給畫面或寫進信件的後端檔案。其他 .cs 的同樣字眼多半是記錄檔訊息，不掃。</summary>
    private static readonly string[] BackendScreenFiles =
    {
        "LogForesight.Core/Service/RunTimingPhases.cs",
        "LogForesight.Core/Analysis/RuleImportPlanner.cs",
        "LogForesight.Web/Services/RuleAdminService.cs",
        "LogForesight.Web/Services/SentinelAdminService.cs",
        "LogForesight.Web/Services/SetupReadinessService.cs",
        "LogForesight.Web/Controllers/Api/SetupController.cs",
        "LogForesight.Web/Services/NetiqDiscoveryService.cs",
        "LogForesight.Web/Filters/RequireViewAllAttribute.cs",
        "LogForesight.Web/Controllers/Api/PrtgEffectivenessController.cs",
        "LogForesight.Web/Controllers/Api/PrtgMonitoringController.cs",
        "LogForesight.Web/Services/HandlingTextHelpers.cs",
        "LogForesight.Web/Services/WorkOrderAiBriefer.cs",
        "LogForesight.Web/Services/DashboardQuestionBriefer.cs",
        "LogForesight.Web/Services/AiInsightService.cs",
        "LogForesight.Web/Services/AiAnalysisHostedService.cs",
        "LogForesight.Web/Services/Mail/MailNotificationService.cs",
        "LogForesight.Web/Services/Mail/WorkOrderDigestBuilder.cs",
        "LogForesight.Web/Services/AdminReminderService.cs",
        "LogForesight.Web/Services/RecordDetailQueryService.cs",
        "LogForesight.Core/Service/NetiqProbeRunner.cs",
        "LogForesight.Web/Services/HealthService.cs",
        "LogForesight.Web/Services/HealthAttention.cs",
        "LogForesight.Web/Services/AiProbeService.cs",
    };

    [Fact]
    public void 畫面說明書與後端訊息不得出現已換掉的名稱()
    {
        var root = FindRepoRoot();
        var web = Path.Combine(root, "LogForesight.Web");
        var offenders = new List<string>();

        void Scan(string file, IEnumerable<(int Line, string Text)> texts)
        {
            foreach (var (line, text) in texts)
                foreach (Match hit in Renamed.Matches(text))
                    offenders.Add($"{Path.GetRelativePath(root, file)}:{line} 含「{hit.Value}」：{text.Trim()}");
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "Views"), "*.cshtml", SearchOption.AllDirectories))
            Scan(file, ScreenTexts(file, File.ReadAllText(file)));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "wwwroot", "js"), "*.js", SearchOption.AllDirectories))
            Scan(file, ScreenTexts(file, File.ReadAllText(file)));

        // 新舊名稱對照那一章一定會寫到舊詞
        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "HelpContent"), "*.md")
                     .Where(f => !Path.GetFileName(f).StartsWith("24-whats-changed.", StringComparison.Ordinal)))
            Scan(file, ScreenTexts(file, File.ReadAllText(file)));

        // manifest 只掃章名：keywords 要留著舊詞，詢問 AI 才找得到章節
        var manifest = Path.Combine(web, "HelpContent", "manifest.json");
        var titles = ManifestTitles(File.ReadAllText(manifest));
        Assert.NotEmpty(titles);
        Scan(manifest, titles.Select((t, i) => (i + 1, t)));

        offenders.AddRange(MissingFiles(root, BackendScreenFiles));
        foreach (var file in BackendScreenFiles.Select(f => Path.Combine(root, f)).Where(File.Exists))
            Scan(file, ScreenTexts(file, File.ReadAllText(file)));

        Assert.True(offenders.Count == 0,
            "發現已換掉的名稱（WEB-SPEC §8.6a）：\n" + string.Join("\n", offenders));
    }

    /// <summary>取出會到使用者眼前的文字（略過註解），附行號</summary>
    private static IEnumerable<(int Line, string Text)> ScreenTexts(string file, string source)
    {
        if (file.EndsWith(".js", StringComparison.Ordinal))
            return HandlerFacingWordingUiTests.ExtractStringLiterals(source);
        if (file.EndsWith(".cshtml", StringComparison.Ordinal))
            source = HandlerFacingWordingUiTests.StripCshtmlComments(source);
        else if (file.EndsWith(".cs", StringComparison.Ordinal))
            source = HandlerFacingWordingUiTests.StripCSharpComments(source);
        return source.Split('\n').Select((text, i) => (i + 1, text));
    }

    private static List<string> ManifestTitles(string json)
    {
        var titles = new List<string>();
        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Walk(item);
            else if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == "title") titles.Add(property.Value.GetString() ?? "");
                    else Walk(property.Value);
                }
        }

        using var document = JsonDocument.Parse(json);
        Walk(document.RootElement);
        return titles;
    }

    private static IEnumerable<string> MissingFiles(string root, IEnumerable<string> files) =>
        files.Where(f => !File.Exists(Path.Combine(root, f))).Select(f => $"掃描清單裡的檔案不存在：{f}");

    [Fact]
    public void 換掉名稱的每個詞都抓得到且不誤抓()
    {
        Assert.All(RenamedTerms, term =>
        {
            Assert.Matches(term.Pattern, term.Hit);
            Assert.DoesNotMatch(Renamed, term.Miss);
        });
    }

    [Theory]
    [InlineData("a.js", "const t = 'AI 降級'; // 註解", true)]
    [InlineData("a.js", "const t = 'ok'; // 可復活", false)]
    [InlineData("a.cs", "var t = \"可復活\";", true)]
    [InlineData("a.cs", "/// <summary>種子</summary>\nvar t = \"RAID 降級\"; // 孤兒", false)]
    [InlineData("a.cshtml", "<p>啟動精靈</p>", true)]
    [InlineData("a.cshtml", "@* 啟動精靈 *@\n<!-- 孤兒 -->", false)]
    public void 換掉名稱的掃描只看會到畫面的文字(string file, string source, bool hit)
    {
        Assert.Equal(hit, ScreenTexts(file, source).Any(t => Renamed.IsMatch(t.Text)));
    }

    [Fact]
    public void 記錄檔訊息裡的舊詞不列入掃描()
    {
        const string logOnly = "LogForesight.Core/Analysis/RuleBootstrapper.cs";
        Assert.Contains("種子", File.ReadAllText(Path.Combine(FindRepoRoot(), logOnly)));
        Assert.DoesNotContain(logOnly, BackendScreenFiles);
    }

    [Fact]
    public void 掃描清單裡的檔案不存在會報錯()
    {
        var missing = Assert.Single(MissingFiles(FindRepoRoot(), new[] { "LogForesight.Web/不存在.cs" }));
        Assert.Contains("不存在.cs", missing);
    }

    [Fact]
    public void 不需要AI的代碼只寫在一個後端檔案()
    {
        var root = FindRepoRoot();
        var files = new[] { "LogForesight.Core", "LogForesight.Web" }
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => HandlerFacingWordingUiTests.StripCSharpComments(File.ReadAllText(f)).Contains("not-needed"))
            .Select(Path.GetFileName);

        Assert.Equal(new[] { "HostDayAiStatus.cs" }, files);
    }

    [Fact]
    public void 前端的AI狀態判定不得自行讀舊欄位()
    {
        var format = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "core", "format.js"));
        var offenders = LegacyAiFieldReads(format);
        Assert.True(offenders.Count == 0,
            "aiStateOf 只把後端的 aiState 換成文字：\n" + string.Join("\n", offenders));
    }

    [Theory]
    [InlineData("return aiStateText(record.aiState, record.aiDegradedAttempts);", 0)]
    [InlineData("const s = `第 ${record.aiDegradedAttempts} 次`;", 0)]
    [InlineData("return record.aiPending ? 'pending' : 'done';", 1)]
    [InlineData("return record.aiAnalyzed ? 'done' : 'none';", 1)]
    [InlineData("return record.aiDegradedAttempts >= 3 ? 'abandoned' : 'done';", 1)]
    public void AI狀態判定的掃描抓得到舊欄位(string body, int count)
    {
        var source = "export function aiStateOf(record) {\n    " + body + "\n}\nconst other = record.aiPending;";
        Assert.Equal(count, LegacyAiFieldReads(source).Count);
    }

    /// <summary>aiStateOf 函式本體裡讀舊欄位的行；格式異常次數只准拿來組「第 N 次」</summary>
    private static List<string> LegacyAiFieldReads(string source)
    {
        var start = source.IndexOf("function aiStateOf(", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 aiStateOf");
        var open = source.IndexOf('{', start);
        var end = open;
        for (var depth = 0; end < source.Length; end++)
        {
            if (source[end] == '{') depth++;
            else if (source[end] == '}' && --depth == 0) break;
        }

        return HandlerFacingWordingUiTests.StripCSharpComments(source[open..end]).Split('\n')
            .Where(line => line.Contains("aiPending") || line.Contains("aiAnalyzed")
                || (line.Contains("aiDegradedAttempts") && !line.Contains("aiStateText(") && !line.Contains('第')))
            .Select(line => line.Trim())
            .ToList();
    }

    [Fact]
    public void 用詞規格列出每個狀態詞且規格不再寫舊畫面名稱()
    {
        var docs = Path.Combine(FindRepoRoot(), "docs");
        var webSpec = File.ReadAllText(Path.Combine(docs, "WEB-SPEC.md"));
        var section = Regex.Match(webSpec, @"^### 8\.6a .*?(?=^### )", RegexOptions.Multiline | RegexOptions.Singleline).Value;

        string[] words =
        {
            "停用", "統計模式", "未啟用", "未設定", "不需要", "不適用", "成功、失敗、部分失敗", "部分取得",
            "已寄出、寄送失敗、部分寄出", "完成", "正常", "就緒", "待處理", "待補、待複查、待寄", "逾期", "資料較舊",
            "資料不完整", "台、主機日、個、張、件", "筆", "已處理、已結案",
        };
        Assert.All(words, word => Assert.Matches($@"(?m)^\s*\| {word} \|", section));

        var oldNames = new Regex(
            "整體工作流|PRTG ?就緒度|啟動精靈|AI 分析中|統計模式（AI 未分析）|只有 admin 看得到|不處理（預設）|涵蓋率缺口|種子有新版|可復活|歷來 M 台|只看暫停的單|有新回覆|已處理主機");
        var offenders = Directory.EnumerateFiles(docs, "*-SPEC.md")
            .Append(Path.Combine(docs, "DESIGN-SYSTEM.md"))
            .SelectMany(file => File.ReadAllText(file).Replace(section, new string('\n', section.Count(c => c == '\n')))
                .Split('\n')
                .Select((text, i) => (File: Path.GetFileName(file), Line: i + 1, Hit: oldNames.Match(text))))
            .Where(x => x.Hit.Success)
            .Select(x => $"{x.File}:{x.Line} 含「{x.Hit.Value}」")
            .ToList();
        Assert.True(offenders.Count == 0, "規格仍寫舊的畫面名稱：\n" + string.Join("\n", offenders));
    }

    /// <summary>從測試組件輸出目錄往上找到含 LogForesight.sln 的專案根目錄</summary>
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }
}
