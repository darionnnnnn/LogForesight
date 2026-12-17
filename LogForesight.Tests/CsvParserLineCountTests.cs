using System.Diagnostics;
using System.Text;
using LogForesight.Web.Services.Import;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// CsvParser 自行逐行計數（第 82 輪批次 C5）：行號斷言，以及對照原 TextFieldParser 設定的固定種子隨機比對
/// （契約是「語意不變的改寫」，只有行號變正確）。
/// </summary>
public class CsvParserLineCountTests
{
    private static CsvTable Parse(string text) =>
        CsvParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(text)), 100);

    private static int[] Lines(string text) => Parse(text).Rows.Select(r => r.LineNumber).ToArray();

    [Fact]
    public void 空行之後的資料列行號計入空行()
    {
        // 標題第 1 行、空行第 2、3 行、資料第 4、5 行
        Assert.Equal(new[] { 4, 5 }, Lines("a,b\n\n\n1,2\n3,4\n"));
        Assert.Equal(new[] { 4, 5 }, Lines("a,b\r\n\r\n\r\n1,2\r\n3,4"));
    }

    [Fact]
    public void 跨行欄位之後的資料列行號計入欄位占的行數()
    {
        // 第 2～4 行是同一筆（引號內兩個換行），下一筆從第 5 行起
        Assert.Equal(new[] { 2, 5, 6 }, Lines("a,b\n1,\"x\ny\nz\"\n3,4\n5,6\n"));
        Assert.Equal(new[] { 2, 4 }, Lines("a,b\r\n1,\"x\r\ny\"\r\n3,4\r\n"));
    }

    [Fact]
    public void 空行與跨行欄位相鄰時行號仍是起始實體行()
    {
        // 1:a,b  2:1,2  3:空  4-5:3,"p\nq"  6:空  7:空  8-9:"r\ns",9  10:空  11:11,12
        var csv = "a,b\n1,2\n\n3,\"p\nq\"\n\n\n\"r\ns\",9\n\n11,12\n";
        Assert.Equal(new[] { 2, 4, 8, 11 }, Lines(csv));
    }

    // ===== 對照實作：原 TextFieldParser 設定（保留原樣，只拿來比對）=====

    private static CsvTable ReferenceParse(string text, int maxRows)
    {
        using var reader = new StringReader(text);
        using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(reader)
        {
            TextFieldType = Microsoft.VisualBasic.FileIO.FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");

        string[]? Read()
        {
            if (parser.EndOfData) return null;
            try { return parser.ReadFields(); }
            catch (Microsoft.VisualBasic.FileIO.MalformedLineException) { throw new CsvParseException("malformed"); }
        }

        var headerFields = Read();
        if (headerFields == null) throw new CsvParseException("empty");
        var headers = headerFields.Select(h => h.Trim()).ToList();
        if (headers.Count == 0 || headers.All(string.IsNullOrWhiteSpace)) throw new CsvParseException("no header");
        if (headers.GroupBy(h => h, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new CsvParseException("dup");

        var table = new CsvTable { Headers = headers };
        while (Read() is { } fields)
        {
            if (fields.All(string.IsNullOrWhiteSpace)) continue;
            if (table.Rows.Count >= maxRows) throw new CsvParseException("max");
            var row = new CsvRow();
            for (var c = 0; c < headers.Count; c++)
                row.Values[headers[c]] = c < fields.Length ? fields[c] : string.Empty;
            table.Rows.Add(row);
        }

        return table;
    }

    private static readonly string[] Tokens =
    {
        "ab", "x", "Y1", "中", " ", " ", "\t", "\u00a0", ",", ",", ",,", "\"", "\"", "\"\"", ",\"", "\",", "\",\"",
        "\r", "\n", "\n", "\r\n", "\r\n", "\n\n", "\"a,b\"", "\"x\ny\"", "\"x\r\ny\""
    };

    private static string RandomCsv(Random rnd)
    {
        var sb = new StringBuilder();
        if (rnd.Next(10) < 7) sb.Append("a,b,c").Append(new[] { "\n", "\r\n", "\r" }[rnd.Next(3)]);
        var n = rnd.Next(1, 16);
        for (var i = 0; i < n; i++) sb.Append(Tokens[rnd.Next(Tokens.Length)]);
        return sb.ToString();
    }

    private static string Esc(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    private static string Describe(CsvTable t) =>
        string.Join("|", t.Headers) + "#" + string.Join("/", t.Rows.Select(r =>
            string.Join("\u0001", t.Headers.Select(h => r.Values[h]))));

    public const int RandomCount = 20000;
    public const int RandomSeed = 8205;

    [Fact]
    public void 隨機CSV解析結果與原TextFieldParser逐欄相同()
    {
        var rnd = new Random(RandomSeed);
        var sw = Stopwatch.StartNew();
        var failures = new List<string>();
        var comparedOk = 0;
        var bothThrew = 0;
        for (var i = 0; i < RandomCount && failures.Count < 5; i++)
        {
            var csv = RandomCsv(rnd);
            CsvTable? expected = null, actual = null;
            Exception? expectedEx = null, actualEx = null;
            try { expected = ReferenceParse(csv, 100000); } catch (Exception ex) { expectedEx = ex; }
            try { actual = CsvParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(csv)), 100000); } catch (Exception ex) { actualEx = ex; }

            if (expectedEx != null)
            {
                if (actualEx == null) failures.Add($"對照擲例外但新實作沒擲：[{Esc(csv)}] -> {Esc(Describe(actual!))}");
                else bothThrew++;
                continue;
            }

            if (actualEx != null) { failures.Add($"新實作擲例外但對照沒擲：[{Esc(csv)}] {actualEx.Message}"); continue; }
            if (Describe(expected!) != Describe(actual!))
                failures.Add($"結果不同：[{Esc(csv)}]\n  對照 {Esc(Describe(expected!))}\n  新   {Esc(Describe(actual!))}");
            else comparedOk++;
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(comparedOk > 3000 && bothThrew > 100, $"有效比對 {comparedOk}、雙方皆擲 {bothThrew}，產生器分布失衡");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"耗時 {sw.Elapsed.TotalSeconds:F1} 秒");
    }
}
