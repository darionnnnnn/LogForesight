using System.Text.Json;
using LogForesight.Core.Analysis;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// AiOutputSanitizer（docs/archive/FEEDBACK-3-PLAN.md #7）：channel 標記清洗＋OpenCC 簡轉繁。
/// </summary>
public class AiOutputSanitizerTests
{
    [Fact]
    public void 整段皆思考無final段_視為空回應()
    {
        // 使用者實際回報樣本的縮影：<|channel>thought 開頭、通篇思考、被 max_tokens 截斷，
        // 從未生成到 final 段
        const string content = "<|channel>thought\n" +
            "User Question: \"依据什么判断是暴力破解而不是用户忘记密码?\"\n" +
            "Context: A maintenance analysis report...\n" +
            "*Self-Correction/Refinement based on strict instructions";

        Assert.Null(AiOutputSanitizer.Sanitize(content));
    }

    [Fact]
    public void thought與final混合_只留final段()
    {
        const string content = "<|channel|>thought<|message|>這是內部思考，不該被看到。" +
            "<|channel|>final<|message|>這是使用者該看到的答案。";

        Assert.Equal("這是使用者該看到的答案。", AiOutputSanitizer.Sanitize(content));
    }

    [Fact]
    public void 缺結尾豎線的channel標記變體也能解析()
    {
        // <|channel>final（第二個豎線缺席）與正常 <|channel|>final 都要接得住
        const string content = "<|channel>thought<|message>思考內容。" +
            "<|channel>final<|message>答案內容。";

        Assert.Equal("答案內容。", AiOutputSanitizer.Sanitize(content));
    }

    [Fact]
    public void 多個final段只取最後一個()
    {
        const string content = "<|channel|>final<|message|>第一版答案（不該被採用）。" +
            "<|channel|>final<|message|>修正後的最終答案。";

        Assert.Equal("修正後的最終答案。", AiOutputSanitizer.Sanitize(content));
    }

    [Fact]
    public void 無任何channel標記時原樣通過清洗()
    {
        const string content = "這是一段正常的回覆，沒有任何 channel 標記。";

        Assert.Equal(content, AiOutputSanitizer.Sanitize(content));
    }

    [Fact]
    public void final段之外殘留的token一併剝除()
    {
        const string content = "<|start|><|channel|>final<|message|>答案內容。<|end|>";

        Assert.Equal("答案內容。", AiOutputSanitizer.Sanitize(content));
    }

    [Theory]
    [InlineData("内存不足", "記憶體不足")]
    [InlineData("网络异常", "網路異常")]
    [InlineData("数据遗失", "資料遺失")]
    [InlineData("默认设定", "預設設定")]
    [InlineData("登录失败", "登入失敗")]
    [InlineData("该硬盘导致系统故障", "該硬碟導致系統故障")]
    [InlineData("用户忘记密码", "使用者忘記密碼")]
    public void 簡體字轉為台灣繁體用詞(string input, string expected)
    {
        Assert.Equal(expected, AiOutputSanitizer.Sanitize(input));
    }

    [Fact]
    public void JSON內容清洗轉換後仍可反序列化且鍵名不變()
    {
        const string content = """{"riskLevel":"高","summary":"检测到网络异常，建议检查该主机的默认设定"}""";

        var sanitized = AiOutputSanitizer.Sanitize(content);
        Assert.NotNull(sanitized);

        using var doc = JsonDocument.Parse(sanitized!);
        Assert.Equal("高", doc.RootElement.GetProperty("riskLevel").GetString());
        Assert.Equal("檢測到網路異常，建議檢查該主機的預設設定", doc.RootElement.GetProperty("summary").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<|start|><|end|>")]
    public void 空白或純token輸入回null(string content)
    {
        Assert.Null(AiOutputSanitizer.Sanitize(content));
    }

    // ── LaTeX 與指令區塊 ─────────────────────────────────────────────────

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static JsonDocument SharedLatexCases() => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(RepoRoot(), "LogForesight.Tests", "JsBehavior", "latex-cases.json")));

    private static Dictionary<string, string> Table(JsonDocument doc, string name) =>
        doc.RootElement.GetProperty(name).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);

    [Fact]
    public void 符號對照表與前端共用的那一份相同()
    {
        using var doc = SharedLatexCases();
        Assert.Equal(Table(doc, "symbols").OrderBy(p => p.Key), LatexSymbols.Symbols.OrderBy(p => p.Key));
        Assert.Equal(Table(doc, "escapes").OrderBy(p => p.Key), LatexSymbols.Escapes.OrderBy(p => p.Key));
    }

    [Fact]
    public void LaTeX共用案例逐字相同()
    {
        using var doc = SharedLatexCases();
        var convert = doc.RootElement.GetProperty("convert").EnumerateArray()
            .Select(c => (Input: c.GetProperty("input").GetString()!, Want: c.GetProperty("want").GetString()!));
        var keep = doc.RootElement.GetProperty("keep").EnumerateArray().Select(c => (Input: c.GetString()!, Want: c.GetString()!));
        var cases = convert.Concat(keep).ToList();
        Assert.Equal(32, cases.Count);

        var wrong = cases.Select(c => (c.Input, c.Want, Got: AiOutputSanitizer.Sanitize(c.Input)))
            .Where(c => c.Got != c.Want).Select(c => $"{c.Input} => {c.Got}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} 例不符\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void 回顯欄位與行內代碼裡的錢號原樣()
    {
        const string content = """{"account":"a$\\to$","raw_message":"cost $\\rightarrow$","summary":"`$\\to$` 與 $\\to$"}""";
        using var doc = JsonDocument.Parse(AiOutputSanitizer.Sanitize(content)!);
        Assert.Equal("a$\\to$", doc.RootElement.GetProperty("account").GetString());
        Assert.Equal("cost $\\rightarrow$", doc.RootElement.GetProperty("raw_message").GetString());
        Assert.Equal("`$\\to$` 與 →", doc.RootElement.GetProperty("summary").GetString());
    }

    [Fact]
    public void 回顯欄位的反斜線只寫一個時保留模型打的字()
    {
        const string content = """{"message":"$\to$","summary":"好"}""";
        using var doc = JsonDocument.Parse(AiOutputSanitizer.Sanitize(content)!);
        Assert.Equal("$\\to$", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void 指令區塊裡的簡體字與LaTeX都不轉()
    {
        const string content = "执行：\n```\necho 内存 $\\to$\n```\n完成 $\\to$ 结束";
        Assert.Equal("執行：\n```\necho 内存 $\\to$\n```\n完成 → 結束", AiOutputSanitizer.Sanitize(content));
    }

    [Fact]
    public void 不同行的錢號不配成一對()
    {
        const string content = "帳號 $\\to 開頭\n結尾 x$";
        Assert.Equal(content, AiOutputSanitizer.Sanitize(content));
    }

    [Theory]
    [InlineData("```json")]
    [InlineData("```")]
    public void 反引號包住的JSON後面還有文字_照樣轉換(string fence)
    {
        var content = fence + "\n" + """{"summary":"网络异常 $\rightarrow$ 中断"}""" + "\n```\n以上是结果";
        var sanitized = AiOutputSanitizer.Sanitize(content)!;

        Assert.Contains("網路異常 → 中斷", sanitized);
        Assert.EndsWith("```\n以上是結果", sanitized);
    }

    [Theory]
    [InlineData("```json\n{\"summary\":\"网络异常")]
    [InlineData("```\n[\"网络异常\",]\n```")]
    public void 反引號包住的JSON解析失敗時_整份仍要轉換(string content) =>
        Assert.Contains("網路異常", AiOutputSanitizer.Sanitize(content));
}
