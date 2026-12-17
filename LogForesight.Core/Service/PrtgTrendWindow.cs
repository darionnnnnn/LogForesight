using LogForesight.Core.Analysis;

namespace LogForesight.Core.Service;

/// <summary>
/// 趨勢規則的取得與窗長：每日管線（評估）與數值缺口補抓（決定要回頭看幾天）共用這一份，不各自解析規則。
/// </summary>
public static class PrtgTrendWindow
{
    /// <summary>已啟用的 PRTG 規則（管線與缺口補抓同一個過濾條件）。</summary>
    public static List<KnownIssueRule> EnabledPrtgRules() => KnownIssueCatalog.Rules
        .Where(r => string.Equals(r.Platform, "prtg", StringComparison.OrdinalIgnoreCase) && r.Enabled)
        .ToList();

    /// <summary>某規則代碼＋感測器分類對應的規則；多筆啟用時取 Id 最小者（管線與補抓一致），<paramref name="matchCount"/> 回報符合筆數。</summary>
    public static KnownIssueRule? SelectRule(IReadOnlyList<KnownIssueRule> rules, string code, string category, out int matchCount)
    {
        var matches = rules.Where(rule =>
                string.Equals(rule.PrtgRuleCode, code, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rule.PrtgSensorCategory, category, StringComparison.OrdinalIgnoreCase))
            .OrderBy(rule => rule.Id, StringComparer.Ordinal).ToArray();
        matchCount = matches.Length;
        return matches.FirstOrDefault();
    }

    /// <summary>
    /// 各類趨勢規則窗長的最大者（磁碟用 <c>RecentWindowDays</c>，其餘三條用 <c>WindowDays</c>）；
    /// 沒有任何啟用的趨勢規則時用磁碟暫定值。
    /// </summary>
    public static int MaxWindowDays(IReadOnlyList<KnownIssueRule> prtgRules)
    {
        var windows = new List<int>();
        if (SelectRule(prtgRules, PrtgRuleEvaluator.RuleDiskFreeTrend, PrtgSensorCategories.Disk, out _)
                ?.PrtgDiskTrendThresholds is { } disk)
            windows.Add(disk.RecentWindowDays);
        foreach (var code in new[] { PrtgRuleEvaluator.RuleMemoryUsedTrend, PrtgRuleEvaluator.RuleCpuLoadTrend, PrtgRuleEvaluator.RulePingLatencyTrend })
        {
            var category = PrtgRuleCatalog.TrendSensorCategory(code);
            if (category is null) continue;
            if (SelectRule(prtgRules, code, category, out _)?.PrtgTrendThresholds is { } t) windows.Add(t.WindowDays);
        }
        return windows.Count == 0 ? PrtgDiskTrendThresholds.Provisional.RecentWindowDays : windows.Max();
    }
}
