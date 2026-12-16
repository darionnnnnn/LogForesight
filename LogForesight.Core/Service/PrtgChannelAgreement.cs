namespace LogForesight.Core.Service;

/// <summary>頻道表的一列：頻道 id、名稱、目前原始值（<c>lastvalue_raw</c>，無值為 null）。</summary>
public sealed record PrtgChannelReading(string Id, string Name, double? Raw);

public enum PrtgChannelVerdict
{
    /// <summary>快照值與歷史值對到同一個頻道</summary>
    Same,
    /// <summary>兩者各自對到不同頻道</summary>
    Different,
    /// <summary>兩邊都有值，但至少一邊對不到任何頻道（不當成一致）</summary>
    Unmatched,
    /// <summary>無法判定：一邊沒有值，或多個頻道同值而兩邊可能是同一個（不算一致，也不算不一致）</summary>
    Inconclusive
}

public sealed record PrtgChannelAgreementResult(PrtgChannelVerdict Verdict, PrtgChannelReading? SnapshotChannel, PrtgChannelReading? HistoryChannel,
    bool SnapshotAmbiguous = false, bool HistoryAmbiguous = false);

/// <summary>
/// 環境探測步驟 8 的判定（純函式，docs/PRTG-SPEC.md 環境探測）：快照取 sensor 的 <c>lastvalue_raw</c>、歷史取
/// historicdata 一列的第一組 <c>value_raw</c>，兩者各自對到頻道表中數值相符的頻道，再看是不是同一個。
/// 一邊是瞬時值、一邊是小時平均，所以用相對容差 <see cref="RelativeTolerance"/>。
/// 只出聲，不影響數值評估（評估的單位可判仍只看型別語意對照）。
/// </summary>
public static class PrtgChannelAgreement
{
    public const double RelativeTolerance = 0.05;

    /// <summary>相對差 ≤ 5%（以兩者絕對值較大者為分母；兩者皆 0 視為相符）。</summary>
    public static bool Matches(double a, double b)
    {
        var scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return scale == 0 || Math.Abs(a - b) <= scale * RelativeTolerance;
    }

    /// <summary>數值相符的頻道中差最小的一個（同差取頻道 id 字串序較小者）；沒有相符或值為 null 回 null。</summary>
    public static PrtgChannelReading? Closest(IEnumerable<PrtgChannelReading> channels, double? value)
    {
        if (value is not { } v) return null;
        return channels
            .Where(c => c.Raw is { } raw && Matches(raw, v))
            .OrderBy(c => Math.Abs(c.Raw!.Value - v))
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// 兩側各自找出容差內相符的頻道：任一側沒有值為無法判定；任一側沒有相符頻道為對不到；兩側都只對到一個時看是不是同一個。
    /// 某一側對到不只一個頻道（多個頻道同值，例如都是 0）時無法確認是哪一個，該側標記 Ambiguous：
    /// 兩側的候選沒有交集仍可判不是同一頻道，有交集就是無法判定——不以 id 序挑一個，否則「剛好同值」會被判成同一頻道。
    /// </summary>
    public static PrtgChannelAgreementResult Compare(IReadOnlyList<PrtgChannelReading> channels, double? snapshotRaw, double? historyRaw)
    {
        if (snapshotRaw is null || historyRaw is null)
            return new PrtgChannelAgreementResult(PrtgChannelVerdict.Inconclusive, null, null);
        var snapshots = Candidates(channels, snapshotRaw.Value);
        var histories = Candidates(channels, historyRaw.Value);
        var snapshotAmbiguous = snapshots.Count > 1;
        var historyAmbiguous = histories.Count > 1;
        var snapshot = snapshots.Count == 1 ? snapshots[0] : null;
        var history = histories.Count == 1 ? histories[0] : null;
        var verdict = snapshots.Count == 0 || histories.Count == 0 ? PrtgChannelVerdict.Unmatched
            : !snapshots.Select(c => c.Id).Intersect(histories.Select(c => c.Id)).Any() ? PrtgChannelVerdict.Different
            : snapshot != null && history != null ? PrtgChannelVerdict.Same
            : PrtgChannelVerdict.Inconclusive;
        return new PrtgChannelAgreementResult(verdict, snapshot, history, snapshotAmbiguous, historyAmbiguous);
    }

    private static List<PrtgChannelReading> Candidates(IEnumerable<PrtgChannelReading> channels, double value) =>
        channels.Where(c => c.Raw is { } raw && Matches(raw, value)).ToList();
}
