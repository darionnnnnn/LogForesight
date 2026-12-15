using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

/// <summary>環境探測步驟 8：快照與歷史兩來源是不是同一頻道（第 85 輪 B1）。</summary>
public sealed class PrtgChannelAgreementTests
{
    private static readonly List<PrtgChannelReading> Meminfo =
    [
        new("0", "Percent Available Memory", 8),
        new("1", "Available Memory", 93),
        new("2", "Total", null)
    ];

    [Fact]
    public void B1_2_兩來源同一頻道_標示一致並指出頻道()
    {
        var result = PrtgChannelAgreement.Compare(Meminfo, 8.1, 7.9);
        Assert.Equal(PrtgChannelVerdict.Same, result.Verdict);
        Assert.Equal("0", result.SnapshotChannel!.Id);
    }

    [Fact]
    public void B1_6_本站台Meminfo型態_歷史第一組8快照93_判定不一致並指出兩個頻道()
    {
        var result = PrtgChannelAgreement.Compare(Meminfo, snapshotRaw: 93, historyRaw: 8);
        Assert.Equal(PrtgChannelVerdict.Different, result.Verdict);
        Assert.Equal("1", result.SnapshotChannel!.Id);
        Assert.Equal("0", result.HistoryChannel!.Id);
    }

    [Theory]
    [InlineData(96, true)]
    [InlineData(94, false)]
    public void B1_3_相對差4百分比相符_6百分比不相符(double value, bool matches)
    {
        Assert.Equal(matches, PrtgChannelAgreement.Matches(100, value));
        Assert.Equal(matches, PrtgChannelAgreement.Matches(value, 100));
    }

    [Fact]
    public void B1_3_沒有任何頻道相符_明說且不當成一致()
    {
        var result = PrtgChannelAgreement.Compare(Meminfo, snapshotRaw: 50, historyRaw: 51);
        Assert.Equal(PrtgChannelVerdict.Unmatched, result.Verdict);
        Assert.Null(result.SnapshotChannel);
        Assert.Null(result.HistoryChannel);
        Assert.Equal(PrtgChannelVerdict.Unmatched, PrtgChannelAgreement.Compare(Meminfo, 8, null).Verdict);
    }

    [Fact]
    public void 兩個頻道都在容差內_取差最小的()
    {
        var channels = new List<PrtgChannelReading> { new("0", "A", 100), new("1", "B", 102) };
        Assert.Equal("1", PrtgChannelAgreement.Closest(channels, 101.8)!.Id);
        Assert.True(PrtgChannelAgreement.Matches(0, 0));
    }

    [Fact]
    public void 解析_頻道表含lastvalue_raw_sensor表與歷史第一組值()
    {
        var channels = PrtgProbeRunner.ParseChannels("""{"channels":[{"objid":0,"name":"Percent","lastvalue_raw":8.5},{"objid":"1","name":"Avail","lastvalue_raw":""}]}""");
        Assert.Equal(2, channels.Count);
        Assert.Equal(8.5, channels[0].Raw);
        Assert.Null(channels[1].Raw);
        Assert.Equal(93, PrtgProbeRunner.ParseSensorLastValueRaw("""{"sensors":[{"objid":5,"lastvalue_raw":1},{"objid":7,"lastvalue_raw":93}]}""", 7));
        Assert.Equal(8, PrtgProbeRunner.ParseFirstHistoricValueRaw(
            """{"histdata":[{"datetime":"x","value":"8 %","value_raw":8,"value":"93 MB","value_raw":93}]}"""));
        Assert.Null(PrtgProbeRunner.ParseFirstHistoricValueRaw("""{"histdata":[]}"""));
    }

    [Theory]
    [InlineData(95, true)]
    [InlineData(94.9, false)]
    public void B1_3_恰好5百分比算相符_超過一點不算(double value, bool matches) =>
        Assert.Equal(matches, PrtgChannelAgreement.Matches(100, value));

    [Fact]
    public void 兩個頻道同值_無法分辨是哪一個_不判成同一頻道()
    {
        var channels = new List<PrtgChannelReading> { new("0", "A", 0), new("1", "B", 0), new("2", "C", 50) };
        var result = PrtgChannelAgreement.Compare(channels, 0, 0);
        Assert.Equal(PrtgChannelVerdict.Unmatched, result.Verdict);
        Assert.True(result.SnapshotAmbiguous);
        Assert.True(result.HistoryAmbiguous);

        var unique = PrtgChannelAgreement.Compare(channels, 50, 49);
        Assert.Equal(PrtgChannelVerdict.Same, unique.Verdict);
        Assert.False(unique.SnapshotAmbiguous);
        Assert.Equal("2", unique.SnapshotChannel!.Id);
    }
}
