using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace LogForesight.Core.Analysis;

/// <summary>
/// AI 文字裡的 LaTeX 換成對應字元。規則與前端 core/markdown-lite.js 相同，
/// 兩邊共用案例檔 LogForesight.Tests/JsBehavior/latex-cases.json（含兩張對照表）。呼叫端一次只給一行裡、行內代碼以外的一段。
/// </summary>
internal static class LatexSymbols
{
    internal static readonly FrozenDictionary<string, string> Symbols = new Dictionary<string, string>
    {
        ["rightarrow"] = "→", ["to"] = "→", ["leftarrow"] = "←", ["gets"] = "←", ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐",
        ["leftrightarrow"] = "↔", ["uparrow"] = "↑", ["downarrow"] = "↓", ["leq"] = "≤", ["le"] = "≤", ["geq"] = "≥",
        ["ge"] = "≥", ["neq"] = "≠", ["ne"] = "≠", ["approx"] = "≈", ["times"] = "×", ["pm"] = "±", ["cdot"] = "·",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static readonly FrozenDictionary<string, string> Escapes = new Dictionary<string, string>
    {
        ["%"] = "%", ["_"] = "_", [","] = " ", [" "] = " ",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly Regex Inline = new(@"(\$\$?)\s*\\([A-Za-z]+)\s*\1", RegexOptions.Compiled);
    private static readonly Regex Wrap = new(@"\\(?:text|mathrm)\{([^{}]*)\}", RegexOptions.Compiled);
    private static readonly Regex Token = new(@"\\(?:text|mathrm)\{([^{}]*)\}|\\([A-Za-z]+|.)", RegexOptions.Compiled);
    private static readonly Regex Unescape = new(@"\\([%_])", RegexOptions.Compiled);
    private static readonly Regex Pair = new(
        @"(^|[^A-Za-z0-9\\])(\$\$?)(?![\s$])(?=[^$]*\\)([^$]*[^$\s])\2(?![A-Za-z0-9_])", RegexOptions.Compiled);

    public static string Replace(string text)
    {
        if (!text.Contains('$')) return text;
        text = Pair.Replace(text, ConvertPair);
        return Inline.Replace(text, m => Symbols.GetValueOrDefault(m.Groups[2].Value, m.Value));
    }

    private static string ConvertPair(Match m)
    {
        var body = m.Groups[3].Value;
        // 包裹以外出現非 ASCII：是一般文字剛好夾在兩個錢號中間，不是數學式
        if (Wrap.Replace(body, "").Any(c => c is < ' ' or > '~')) return m.Value;
        var text = Token.Replace(body, t => t.Groups[1].Success
            ? Unescape.Replace(t.Groups[1].Value, "$1")
            : Symbols.TryGetValue(t.Groups[2].Value, out var s) ? s : Escapes.GetValueOrDefault(t.Groups[2].Value, t.Value));
        return text.IndexOfAny(['\\', '{', '}']) >= 0 ? m.Value : m.Groups[1].Value + text;
    }

    // ── JSON 原文：解析前把 $…$ 裡只寫一個的反斜線補成兩個 ───────────────
    // $\rightarrow$ 在 JSON 裡是合法的 \r 跳脫、$\times$ 是 \t，解析後指令就認不得；$\leq$ 則整段解析失敗。

    // 開頭 $ 前面可以是 JSON 的 \n、\r、\t（原文看起來是英文字母）；內側不得跨過字串的引號
    private const string JsonBoundary = @"(?:(?<![A-Za-z0-9\\])|(?<=(?<!\\)(?:\\\\)*\\[nrt]))";

    private static readonly Regex JsonPair = new(
        JsonBoundary + @"(\$\$?)(?![\s$])(?=[^$""\r\n]*\\)[^$""\r\n]*[^$\s""]\1(?![A-Za-z0-9_])", RegexOptions.Compiled);

    private static readonly Regex JsonInline = new(@"(\$\$?)\s*\\[A-Za-z]+\s*\1", RegexOptions.Compiled);

    private static readonly Regex LoneBackslash = new(
        @"\\\\|\\(?=(?:" + string.Join('|', Symbols.Keys.Concat(["text", "mathrm"])) + @")(?![A-Za-z])|[%_, ])",
        RegexOptions.Compiled);

    public static string EscapeInJson(string json)
    {
        if (!json.Contains('$')) return json;
        static string Double(Match m) => LoneBackslash.Replace(m.Value, b => b.Length == 2 ? b.Value : @"\\");
        return JsonInline.Replace(JsonPair.Replace(json, Double), Double);
    }
}
