using System.Text;

namespace LogForesight.Web.Services.Import;

/// <summary>解析後的 CSV：標題列 ＋ 資料列（每列已對應成 欄位名→值）</summary>
public class CsvTable
{
    public List<string> Headers { get; init; } = new();

    public List<CsvRow> Rows { get; init; } = new();
}

public class CsvRow
{
    /// <summary>檔案中的實際行號（含標題列），錯誤訊息要指得出是哪一行</summary>
    public int LineNumber { get; init; }

    public Dictionary<string, string> Values { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public string Get(string header) => Values.TryGetValue(header, out var value) ? value.Trim() : string.Empty;

    /// <summary>多值欄位（groups / owners）：以分號分隔，避開 CSV 本身的逗號</summary>
    public List<string> GetMultiple(string header)
    {
        var raw = Get(header);
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();

        return raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>欄位是否存在且有值（區分「沒填 = 不變」與「填空 = 清空」的關鍵）</summary>
    public bool HasValue(string header) => !string.IsNullOrWhiteSpace(Get(header));

    /// <summary>1/0/true/false；空白回傳 defaultValue</summary>
    public bool? GetBool(string header)
    {
        var raw = Get(header);
        if (string.IsNullOrWhiteSpace(raw)) return null;

        return raw.ToLowerInvariant() switch
        {
            "1" or "true" or "y" or "yes" => true,
            "0" or "false" or "n" or "no" => false,
            _ => null
        };
    }
}

public class CsvParseException : Exception
{
    public CsvParseException(string message) : base(message) { }
}

/// <summary>
/// CSV 解析（docs/WEB-SPEC.md §9.9）：自行逐行讀取並計數，切欄語意與原先採用的
/// <c>TextFieldParser</c>（分隔符號 ","、欄位可用雙引號包覆、不修剪空白）逐欄相同——
/// 雙引號包覆、"" 跳脫、跨行的引號欄位（Excel 儲存格內換行）、空行略過。
/// 自寫的原因：<c>TextFieldParser</c> 略過空行時 <c>LineNumber</c> 不計入，空行之後的錯誤行號會偏小。
/// 這裡的「第 N 行」＝該筆資料起始的實體行號（從 1 起算，空行計入，跨行欄位占幾行就算幾行）。
/// 另負責本專案的需求：UTF-8 BOM 容錯、欄位名不分大小寫、列數上限在讀取當下就擋。
/// </summary>
public static class CsvParser
{
    public static CsvTable Parse(Stream stream, int maxRows)
    {
        // detectEncodingFromByteOrderMarks：Excel 另存的 CSV 幾乎都帶 BOM，
        // 不處理的話第一個欄位名會多出一個看不見的字元，變成「找不到 account 欄位」
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new LineReader(reader);

        var headerFields = ReadRecord(lines, out _);
        if (headerFields == null)
            throw new CsvParseException("檔案是空的。");

        var headers = headerFields.Select(h => h.Trim()).ToList();
        if (headers.Count == 0 || headers.All(string.IsNullOrWhiteSpace))
            throw new CsvParseException("找不到標題列（第一行必須是欄位名稱）。");

        var duplicated = headers.GroupBy(h => h, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicated.Count > 0)
            throw new CsvParseException($"標題列有重複的欄位名稱：{string.Join("、", duplicated)}。");

        var table = new CsvTable { Headers = headers };
        while (ReadRecord(lines, out var lineNumber) is { } fields)
        {
            if (fields.All(string.IsNullOrWhiteSpace)) continue;

            // 讀到第 maxRows + 1 列就停：不先把整份檔案讀進記憶體再檢查
            if (table.Rows.Count >= maxRows)
                throw new CsvParseException($"資料列數超過上限 {maxRows} 列，請分批匯入。");

            var row = new CsvRow { LineNumber = lineNumber };
            for (var c = 0; c < headers.Count; c++)
                row.Values[headers[c]] = c < fields.Length ? fields[c] : string.Empty;
            table.Rows.Add(row);
        }

        return table;
    }

    /// <summary>逐實體行讀取（CRLF、CR、LF 皆為行尾），並記錄已讀到第幾行。</summary>
    private sealed class LineReader
    {
        private readonly TextReader _reader;

        public LineReader(TextReader reader) => _reader = reader;

        /// <summary>最後一次讀出的那一行的實體行號（從 1 起）。</summary>
        public int Current { get; private set; }

        /// <summary>下一行的原始行尾（供跨行引號欄位還原換行用）；沒有下一行回傳 null。</summary>
        public string? Next(out string terminator)
        {
            terminator = string.Empty;
            if (_reader.Peek() < 0) return null;

            var sb = new StringBuilder();
            int ch;
            while ((ch = _reader.Read()) >= 0)
            {
                if (ch == '\n') { terminator = "\n"; break; }
                if (ch == '\r')
                {
                    if (_reader.Peek() == '\n') { _reader.Read(); terminator = "\r\n"; }
                    else terminator = "\r";
                    break;
                }
                sb.Append((char)ch);
            }

            Current++;
            return sb.ToString();
        }
    }

    private static bool IsBlank(string line) => line.Length == 0 || line.All(char.IsWhiteSpace);

    /// <summary>讀下一筆紀錄；回傳 null 表示檔案結束。<paramref name="lineNumber"/> 是這筆紀錄起始的實體行號（從 1 起）。</summary>
    private static string[]? ReadRecord(LineReader lines, out int lineNumber)
    {
        lineNumber = lines.Current;
        string? line;
        string terminator;
        // 空行（含只有空白的行）略過，但行號照算
        do
        {
            line = lines.Next(out terminator);
            if (line == null) return null;
        } while (IsBlank(line));

        lineNumber = lines.Current;
        var fields = new List<string>();
        var pos = 0;
        while (true)
        {
            var start = pos;
            while (start < line.Length && char.IsWhiteSpace(line[start])) start++;

            if (start < line.Length && line[start] == '"')
            {
                var sb = new StringBuilder();
                var p = start + 1;
                while (true)
                {
                    var q = line.IndexOf('"', p);
                    if (q < 0)
                    {
                        // 引號跨行：接上原始行尾與下一行
                        sb.Append(line, p, line.Length - p).Append(terminator);
                        // 接續行同樣略過空行（TextFieldParser 的行為，引號內的空行不會進欄位值），行號照算
                        do { line = lines.Next(out terminator); } while (line != null && IsBlank(line));
                        if (line == null)
                            throw new CsvParseException($"第 {lineNumber} 行的引號沒有成對結束，請檢查該行的雙引號。");
                        p = 0;
                        continue;
                    }

                    sb.Append(line, p, q - p);
                    if (q + 1 < line.Length && line[q + 1] == '"')
                    {
                        sb.Append('"');
                        p = q + 2;
                        continue;
                    }

                    p = q + 1;
                    break;
                }

                fields.Add(sb.ToString());
                var afterQuote = p;
                while (p < line.Length && char.IsWhiteSpace(line[p])) p++;
                // 右引號之後還有空白、且是檔尾沒有行尾符號的最後一行：TextFieldParser 會多切出一個空欄位
                if (p >= line.Length)
                {
                    if (p > afterQuote && terminator.Length == 0) fields.Add(string.Empty);
                    break;
                }
                if (line[p] != ',')
                    throw new CsvParseException($"第 {lines.Current} 行的引號沒有成對結束，請檢查該行的雙引號。");
                pos = p + 1;
                if (pos >= line.Length) { fields.Add(string.Empty); break; }
            }
            else
            {
                var comma = line.IndexOf(',', pos);
                if (comma < 0) { fields.Add(line.Substring(pos)); break; }
                fields.Add(line.Substring(pos, comma - pos));
                pos = comma + 1;
                if (pos >= line.Length) { fields.Add(string.Empty); break; }
            }
        }

        return fields.ToArray();
    }
}
