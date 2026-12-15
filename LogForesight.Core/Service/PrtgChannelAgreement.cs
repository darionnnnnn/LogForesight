namespace LogForesight.Core.Service;

/// <summary>頻道表的一列：頻道 id、名稱、目前原始值（<c>lastvalue_raw</c>，無值為 null）。</summary>
public sealed record PrtgChannelReading(string Id, string Name, double? Raw);

public enum PrtgChannelVerdict
{
    /// <summary>快照值與歷史值對到同一個頻道</summary>
    Same,
    /// <summary>兩者各自對到不同頻道</summary>
    Different,
    /// <summary>至少一邊對不到任何頻道（不當成一致）</summary>
    Unmatched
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
    /// 某一側的值在容差內對到不只一個頻道（多個頻道的值相同）時，無法確認是哪一個：該側視為對不到並標記 Ambiguous，
    /// 否則兩側各以 id 字串序挑一個，會把「剛好同值」誤判成同一頻道。
    /// </summary>
    public static PrtgChannelAgreementResult Compare(IReadOnlyList<PrtgChannelReading> channels, double? snapshotRaw, double? historyRaw)
    {
        var snapshotAmbiguous = IsAmbiguous(channels, snapshotRaw);
        var historyAmbiguous = IsAmbiguous(channels, historyRaw);
        var snapshot = snapshotAmbiguous ? null : Closest(channels, snapshotRaw);
        var history = historyAmbiguous ? null : Closest(channels, historyRaw);
        var verdict = snapshot == null || history == null ? PrtgChannelVerdict.Unmatched
            : snapshot.Id == history.Id ? PrtgChannelVerdict.Same
            : PrtgChannelVerdict.Different;
        return new PrtgChannelAgreementResult(verdict, snapshot, history, snapshotAmbiguous, historyAmbiguous);
    }

    private static bool IsAmbiguous(IEnumerable<PrtgChannelReading> channels, double? value) =>
        value is { } v && channels.Count(c => c.Raw is { } raw && Matches(raw, v)) > 1;
}
