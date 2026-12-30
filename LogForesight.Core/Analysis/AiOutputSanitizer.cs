using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LogForesight.Core.Analysis;

/// <summary>
/// AI 原始回覆的清洗（docs/archive/FEEDBACK-3-PLAN.md #7）：地端推理型模型偶爾漏出內部的
/// channel 分段標記（思考過程／最終回覆），且思考與回覆常夾雜簡體中文——
/// PromptGuidelines 的提示詞約束擋不住模型的內在行為，這裡是輸出端的第二道防線。
///
/// <see cref="AIService.ChatAsync"/> 是唯一呼叫點：批次五層分析、Web 互動卡、
/// 浮動對話全部經此清洗，不需要各自處理。
/// </summary>
internal static class AiOutputSanitizer
{
    // 實測看過 <|channel|>thought 與缺結尾豎線的 <|channel>thought 兩種變體，
    // 第二個豎線設為可選（\|?）才能同時接住兩種格式
    private static readonly Regex ChannelMarker = new(@"<\|channel\|?>\s*([a-zA-Z_]+)", RegexOptions.Compiled);
    private static readonly Regex MessageMarker = new(@"<\|message\|?>", RegexOptions.Compiled);

    // 上面兩者之外殘留的任何 <|...|> / <|...> token（如 <|start|>、<|end|>）一律視為雜訊剝除
    private static readonly Regex AnyToken = new(@"<\|[^>]*\|?>", RegexOptions.Compiled);

    private static readonly Lazy<Func<string, string>> TraditionalConverter =
        new(() => OpenCC.OpenCC.Converter("cn", "twp"));

    // 簡體字判定用的 Big5（代碼頁 950）；直接向 provider 取，不做全站註冊
    private static readonly Encoding Big5 =
        CodePagesEncodingProvider.Instance.GetEncoding(950, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback)!;

    /// <summary>
    /// 清洗＋簡轉繁（只轉敘述文字，回顯欄位原樣，見 <see cref="ConvertNarrative"/>）。回 null＝清洗後無有效內容（例如整段皆思考、final 段被截斷）——
    /// 呼叫端據此視同空回應觸發既有重試／降級，不把半截思考當成回覆流進分析結果。
    /// </summary>
    public static string? Sanitize(string content)
    {
        var cleaned = StripChannels(content);
        cleaned = AnyToken.Replace(cleaned, "").Trim();

        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        return ConvertNarrative(cleaned);
    }

    /// <summary>
    /// 回顯欄位的鍵名（帳號、主機名、事件原文等 AI 照抄輸入的值）：這些值必須與輸入逐字相同，
    /// 簡轉繁會把「后」「发」之類的字改掉，帳號與主機名就對不上原始資料。比對不分大小寫。
    /// </summary>
    internal static readonly IReadOnlySet<string> VerbatimKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "host", "hosts", "hostname", "host_name", "account", "accounts", "account_name", "user", "users",
        "username", "user_name", "ip", "ip_address", "source", "event", "events", "event_text", "event_message",
        "message", "messages", "raw", "raw_message", "sample", "samples", "sample_message", "log", "logs",
    };

    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // 行內程式碼（`...`）：自由文字回覆裡模型慣用它標出帳號、主機名與指令，整段原樣保留
    private static readonly Regex CodeSpan = new(@"`[^`\r\n]+`", RegexOptions.Compiled);

    // 項目符號後面緊接三個反引號的那一段
    private static readonly Regex ListMarker = new(@"^(?:[-*]|\d+[.)])\s+(?=```)", RegexOptions.Compiled);

    private const string JsonPlaceholder = "{\u0001}";

    /// <summary>
    /// 簡轉繁與 LaTeX 只作用於敘述文字：JSON 回覆逐欄走訪，字串值轉換，<see cref="VerbatimKeys"/> 下的值（含巢狀）原樣保留；
    /// 簡轉繁逐行判斷，這一行有簡體字（<see cref="IsSimplified"/>）才轉，繁體行整行原樣。非 JSON 的自由文字， `行內程式碼` 與三個反引號包住的指令區塊原樣保留。JSON 前後夾帶的前言／結語視為敘述一併轉換。
    /// 轉換只改字，不產生 JSON 結構字元，所以走訪後重新序列化的結果仍是合法 JSON。
    /// </summary>
    internal static string ConvertNarrative(string cleaned)
    {
        var start = cleaned.IndexOfAny(['{', '[']);
        var end = cleaned.LastIndexOfAny(['}', ']']);
        if (start >= 0 && end > start)
        {
            try
            {
                var node = JsonNode.Parse(LatexSymbols.EscapeInJson(cleaned[start..(end + 1)]));
                if (node != null)
                {
                    // JSON 先換成佔位字再處理前後文：包住它的反引號要當成一對看，分成兩段轉會把收尾那一組認成開頭
                    var around = ConvertText(cleaned[..start] + JsonPlaceholder + cleaned[(end + 1)..]);
                    return around.Replace(JsonPlaceholder, ConvertNode(node, verbatim: false).ToJsonString(JsonOut));
                }
            }
            catch (JsonException)
            {
                // 不是合法 JSON（截斷、重複鍵…）：落到自由文字路徑，交給下游的解析與重試處理
            }
        }

        return ConvertText(cleaned);
    }

    private static JsonNode ConvertNode(JsonNode node, bool verbatim)
    {
        switch (node)
        {
            case JsonObject obj:
                var result = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    result[key] = value == null ? null : ConvertNode(value, verbatim || VerbatimKeys.Contains(key));
                }
                return result;
            case JsonArray arr:
                var list = new JsonArray();
                foreach (var item in arr)
                {
                    list.Add(item == null ? null : ConvertNode(item, verbatim));
                }
                return list;
            case JsonValue v when !verbatim && v.TryGetValue<string>(out var text):
                return JsonValue.Create(ConvertText(text))!;
            default:
                return node.DeepClone();
        }
    }

    /// <summary>只換 LaTeX、不簡轉繁：給已經存下來的舊 AI 文字輸出用（主機排行 CSV）</summary>
    internal static string ReplaceLatex(string text) => ConvertText(text, toTraditional: false);

    /// <summary>逐行處理：指令區塊與行內代碼原樣；其餘換掉 LaTeX，這一行有簡體字才簡轉繁</summary>
    internal static string ConvertText(string text, bool toTraditional = true)
    {
        if (text.Length == 0) return text;
        var lines = text.Split('\n');
        var (inFence, inCodeBlock) = (false, false);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            // 清單項目的內文直接是三個反引號：同樣是區塊開頭（和前端同一判斷）。區塊裡的行不剝項目符號
            if (!inFence) trimmed = ListMarker.Replace(trimmed, "");
            // 同一行後面還有反引號的是行內代碼（整個指令寫在一行），不是區塊的開頭或結尾；和前端同一判斷
            if (trimmed.StartsWith("```", StringComparison.Ordinal) && !trimmed.TrimStart('`').Contains('`'))
            {
                inFence = !inFence;
                inCodeBlock = inFence && !WrapsReply(trimmed, lines, i);
                continue;
            }
            if (!inCodeBlock) lines[i] = ConvertLine(lines[i], toTraditional);
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// 模型常用三個反引號把整份 JSON 回覆包起來：那是回覆本身，不是指令區塊。
    /// 當成指令區塊的話，解析失敗時整份都不轉，簡體字直接出現在畫面上。
    /// </summary>
    private static bool WrapsReply(string opening, string[] lines, int fence)
    {
        var info = opening[3..].Trim();
        if (info.Equals("json", StringComparison.OrdinalIgnoreCase)) return true;
        var first = info.Length > 0 ? info : lines.Skip(fence + 1).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return first.StartsWith('{') || first.StartsWith('[');
    }

    private static string ConvertLine(string line, bool toTraditional)
    {
        var codes = CodeSpan.Matches(line);
        // 整段都轉會改掉正確的繁體字（項目→專案、權限→許可權），所以只轉有簡體字的行
        var simplified = toTraditional && HasSimplified(codes.Count == 0 ? line : CodeSpan.Replace(line, " "));

        string Segment(string s)
        {
            s = LatexSymbols.Replace(s);
            // OpenCC 的兩個過度轉換還原
            return simplified ? TraditionalConverter.Value(s).Replace("許可權", "權限").Replace("臺", "台") : s;
        }

        var sb = new StringBuilder();
        var last = 0;
        foreach (Match m in codes)
        {
            sb.Append(Segment(line[last..m.Index])).Append(m.Value);
            last = m.Index + m.Length;
        }
        return sb.Append(Segment(line[last..])).ToString();
    }

    /// <summary>
    /// 一個漢字符合任一項就算簡體，兩項都要求單獨轉換會變成別的字：Big5 沒有這個字；或在 Big5 的次常用字區（C940～F9D5）。
    /// 常用字區的字（台、后、里…）繁體文章本來就用；轉換不會改的罕用字（人名的堃、𠮷）不能讓整行被當成簡體。符號不看。
    /// </summary>
    internal static bool IsSimplified(Rune rune)
    {
        if (rune.Value is not (>= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0x20000)) return false;
        var ch = rune.ToString();
        try
        {
            var bytes = Big5.GetBytes(ch);
            var code = bytes.Length == 2 ? (bytes[0] << 8) | bytes[1] : 0;
            if (code is < 0xC940 or > 0xF9D5) return false;
        }
        catch (EncoderFallbackException)
        {
            // Big5 沒有這個字：只看下面的轉換結果
        }
        return TraditionalConverter.Value(ch) != ch;
    }

    private static bool HasSimplified(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (IsSimplified(rune)) return true;
        return false;
    }

    /// <summary>
    /// 只保留最後一個 final 段（channel 標記後緊接 message 標記之後、下一個 channel 標記
    /// 之前的文字）；沒有 channel 標記時原樣回傳（下游 AnyToken 仍會掃一次殘留 token）；
    /// 有 channel 標記但沒有 final 段（例如 final 段被 max_tokens 截斷前根本沒生成到）
    /// 視為整段皆思考，回空字串。
    /// </summary>
    private static string StripChannels(string content)
    {
        var matches = ChannelMarker.Matches(content);
        if (matches.Count == 0) return content;

        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var marker = matches[i];
            if (!string.Equals(marker.Groups[1].Value, "final", StringComparison.OrdinalIgnoreCase)) continue;

            var afterMarker = content[(marker.Index + marker.Length)..];
            var messageMatch = MessageMarker.Match(afterMarker);
            var start = messageMatch.Success ? messageMatch.Index + messageMatch.Length : 0;

            // 下一個 channel 標記的位置（若有）是這個 final 段的結尾；沒有下一段就到字尾
            var end = i + 1 < matches.Count
                ? Math.Max(start, matches[i + 1].Index - (marker.Index + marker.Length))
                : afterMarker.Length;

            return afterMarker[start..Math.Min(end, afterMarker.Length)];
        }

        return "";
    }
}
