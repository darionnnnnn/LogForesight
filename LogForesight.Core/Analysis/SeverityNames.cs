namespace LogForesight.Core.Analysis;

/// <summary>規則嚴重度的畫面用字（提示詞、風險報告共用）</summary>
public static class SeverityNames
{
    public static string Zh(string severity) =>
        severity switch { "High" or "Critical" => "高", "Medium" => "中", "Low" => "低", _ => severity };
}
