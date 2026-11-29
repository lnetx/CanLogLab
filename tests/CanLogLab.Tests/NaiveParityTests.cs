using CanLogLab.Core;

namespace CanLogLab.Tests;

public class NaiveParityTests
{
    [Fact]
    public void NaiveLoaderMatchesColumnarIndex()
    {
        using var file = new TempAscFile(SampleLog.Text);
        using var index = AschParser.Build(file.Path);

        var naive = NaiveLogLoader.Load(file.Path);

        Assert.Equal(index.Count, naive.Count);
        for (int row = 0; row < index.Count; row++)
        {
            var frame = naive[row];
            Assert.Equal(index.TimestampsUs[row], frame.TimestampUs);
            Assert.Equal(AschFormat.FormatTimestamp(index.TimestampsUs[row]), frame.Timestamp);
            Assert.Equal(index.Channels[row].ToString(), frame.Channel);
            Assert.Equal(index.FormatId(row), frame.Id);
            Assert.Equal(index.DirectionText(row), frame.Direction);
            Assert.Equal(index.Dlc[row].ToString(), frame.Dlc);
            Assert.Equal(index.FormatPayload(row), frame.Data);
        }
    }

    [Fact]
    public void NaiveLoaderHonorsMaxFrames()
    {
        using var file = new TempAscFile(SampleLog.Text);

        var naive = NaiveLogLoader.Load(file.Path, maxFrames: 2);

        Assert.Equal(2, naive.Count);
        Assert.Equal("0.001000", naive[0].Timestamp);
    }

    [Fact]
    public void NaiveLoaderParsesVectorCanFdDialect()
    {
        const string text =
            "   0.003837 CANFD   2 Rx        617   0 0 a 16 " +
            "01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10   202015  206\n" +
            "   0.139900    SV: 3 0 1 ::CANoe::UnknownSysVar = \"x\"\n";

        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);
        var naive = NaiveLogLoader.Load(file.Path);

        Assert.Single(naive);
        Assert.Equal(index.TimestampsUs[0], naive[0].TimestampUs);
        Assert.Equal(index.Ids[0].ToString("X"), naive[0].Id);
        Assert.Equal(index.FormatPayload(0), naive[0].Data);
        Assert.Equal("16", naive[0].Dlc);
    }
}
