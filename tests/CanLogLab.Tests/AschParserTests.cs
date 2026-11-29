using CanLogLab.Core;

namespace CanLogLab.Tests;

public class AschParserTests
{
    [Fact]
    public void ParsesAllColumns()
    {
        using var file = new TempAscFile(SampleLog.Text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(5, index.Count);

        Assert.Equal(1_000, index.TimestampsUs[0]);
        Assert.Equal(new uint[] { 0x18FEF100, 0x123, 0x7DF, 0x18FF50E5, 0x18FEF100 }, index.Ids.ToArray());
        Assert.Equal(new byte[] { 8, 3, 0, 8, 2 }, index.Dlc.ToArray());
        Assert.Equal(new byte[] { 1, 2, 1, 2, 1 }, index.Channels.ToArray());

        Assert.True(index.IsExtended(0));
        Assert.False(index.IsExtended(1));
        Assert.True(index.IsExtended(3));

        Assert.False(index.IsTx(0));
        Assert.True(index.IsTx(1));
        Assert.True(index.IsRemote(2));
    }

    [Fact]
    public void FormatsRowsLazily()
    {
        using var file = new TempAscFile(SampleLog.Text);
        using var index = AschParser.Build(file.Path);

        var row = new CanFrameRow(index, 0);

        Assert.Equal("0.001000", row.Time);
        Assert.Equal("18FEF100x", row.Id);
        Assert.Equal("Rx", row.Direction);
        Assert.Equal("1", row.Channel);
        Assert.Equal("8", row.Dlc);
        Assert.Equal("11 22 33 44 55 66 77 88", row.Data);
    }

    [Fact]
    public void InlineAndLazyModesProduceIdenticalPayloads()
    {
        using var file = new TempAscFile(SampleLog.Text);
        using var inline = AschParser.Build(file.Path, PayloadMode.Inline);
        using var lazy = AschParser.Build(file.Path, PayloadMode.LazyFile);

        Assert.Equal(inline.Count, lazy.Count);
        for (int row = 0; row < inline.Count; row++)
        {
            Assert.Equal(inline.FormatPayload(row), lazy.FormatPayload(row));
            Assert.Equal(inline.TimestampsUs[row], lazy.TimestampsUs[row]);
            Assert.Equal(inline.Ids[row], lazy.Ids[row]);
            Assert.Equal(inline.Dlc[row], lazy.Dlc[row]);
            Assert.Equal(inline.Flags[row], lazy.Flags[row]);
        }
    }

    [Fact]
    public void LazyModeKeepsRowsReadableWithoutPayloadArena()
    {
        using var file = new TempAscFile(SampleLog.Text);
        using var inline = AschParser.Build(file.Path, PayloadMode.Inline);
        using var lazy = AschParser.Build(file.Path, PayloadMode.LazyFile);

        // 经典 CAN 的 payload 是 8 字节，和 lazy 模式的行偏移大小相同，内存持平
        Assert.Equal(inline.IndexBytes, lazy.IndexBytes);
        Assert.Equal("11 22 33 44 55 66 77 88", lazy.FormatPayload(0));
        Assert.Equal("DE AD BE EF 00 01 02 03", lazy.FormatPayload(3));
    }

    [Fact]
    public void LazyModeUsesLessMemoryForLongPayloads()
    {
        const string text = "   0.001000 1  18FEF100x Rx d 12 00 01 02 03 04 05 06 07 08 09 0A 0B\n";
        using var file = new TempAscFile(text);
        using var inline = AschParser.Build(file.Path, PayloadMode.Inline);
        using var lazy = AschParser.Build(file.Path, PayloadMode.LazyFile);

        Assert.True(lazy.IndexBytes < inline.IndexBytes);
        Assert.Equal(inline.FormatPayload(0), lazy.FormatPayload(0));
    }

    [Fact]
    public void AcceptsLinesWithoutTrailingNewline()
    {
        string text = SampleLog.Text.Replace("\r\n", "\n").TrimEnd('\n');
        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(5, index.Count);
        Assert.Equal("99 88", index.FormatPayload(4));
    }

    [Fact]
    public void HandlesEmptyAndHeaderOnlyFiles()
    {
        using var empty = new TempAscFile(string.Empty);
        using var headerOnly = new TempAscFile(
            "date Thu Nov 27 10:00:00.000 am 2026\nbase hex  timestamps absolute\nEnd TriggerBlock\n");

        using var emptyIndex = AschParser.Build(empty.Path);
        using var headerIndex = AschParser.Build(headerOnly.Path);

        Assert.Equal(0, emptyIndex.Count);
        Assert.Equal(0, headerIndex.Count);
        Assert.Equal(0, headerIndex.IndexBytes);
    }

    [Fact]
    public void SkipsGarbageAndInvalidLines()
    {
        const string text =
            "   0.001000 1  123             Rx   d 1 AA\n" +
            "garbage line here\n" +
            "   0.002000 1  ZZZ             Rx   d 1 AA\n" +
            "   0.003000 1  456             Rx   q 1 AA\n" +
            "   0.004000 1  789             Rx   d 1 BB\n";

        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(2, index.Count);
        Assert.Equal(0x123u, index.Ids[0]);
        Assert.Equal(0x789u, index.Ids[1]);
    }

    [Fact]
    public void SupportsCanFdPayloadsLongerThanEightBytes()
    {
        const string text = "   0.001000 1  18FEF100x Rx d 12 00 01 02 03 04 05 06 07 08 09 0A 0B\n";
        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(1, index.Count);
        Assert.True(index.IsFd(0));
        Assert.Equal("00 01 02 03 04 05 06 07 08 09 0A 0B", index.FormatPayload(0));
    }

    [Fact]
    public void ParsesVectorCanFdDialect()
    {
        const string text =
            "   0.003837 CANFD   2 Rx        617                                   0 0 a 16 " +
            "01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10   202015  206   301000 800100ee\n" +
            "   0.004153 CANFD   2 Tx        18FEF100x   0 0 8  8 11 22 33 44 55 66 77 88   193015  197\n" +
            "   0.139900    SV: 3 0 1 ::CANoe::UnknownSysVar = \"::XCP::AB920::Foo\"\n" +
            "1.006316 2  Statistic: D 1085 R 0 XD 0 XR 0 E 0 O 0 B 20.96%\n" +
            "   0.056316 CAN 2 Status:chip status error active\n";

        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(2, index.Count);
        Assert.Equal(3_837, index.TimestampsUs[0]);
        Assert.Equal(0x617u, index.Ids[0]);
        Assert.Equal(16, index.Dlc[0]);
        Assert.Equal(2, index.Channels[0]);
        Assert.False(index.IsTx(0));
        Assert.True(index.IsFd(0));
        Assert.Equal("01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10", index.FormatPayload(0));

        Assert.Equal(0x18FEF100u, index.Ids[1]);
        Assert.True(index.IsExtended(1));
        Assert.True(index.IsTx(1));
        Assert.Equal(8, index.Dlc[1]);
        Assert.Equal("11 22 33 44 55 66 77 88", index.FormatPayload(1));
    }

    [Fact]
    public void ParsesCanFdWithSymbolicNameColumn()
    {
        const string text =
            "   0.001000 CANFD   1 Rx        123  EngineData   0 0 8  8 AA BB CC DD EE FF 00 11  1 2 3\n";

        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(1, index.Count);
        Assert.Equal(8, index.Dlc[0]);
        Assert.Equal("AA BB CC DD EE FF 00 11", index.FormatPayload(0));
    }

    [Fact]
    public void LazyModeHandlesCanFdDialect()
    {
        const string text =
            "   0.003837 CANFD   2 Rx        617   0 0 a 16 " +
            "01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10   202015  206\n";

        using var file = new TempAscFile(text);
        using var inline = AschParser.Build(file.Path, PayloadMode.Inline);
        using var lazy = AschParser.Build(file.Path, PayloadMode.LazyFile);

        Assert.Equal(inline.FormatPayload(0), lazy.FormatPayload(0));
        Assert.Equal(16, lazy.GetPayload(0, stackalloc byte[64]));
    }

    [Fact]
    public void SupportsNegativeTimestamps()
    {
        const string text = "  -0.000500 1  123 Rx d 1 AA\n   0.000500 1  123 Rx d 1 BB\n";
        using var file = new TempAscFile(text);
        using var index = AschParser.Build(file.Path);

        Assert.Equal(-500, index.TimestampsUs[0]);
        Assert.Equal(500, index.TimestampsUs[1]);
    }

    [Theory]
    [InlineData("0.000001", 1)]
    [InlineData("1.5", 1_500_000)]
    [InlineData("12.3456789", 12_345_678)]
    [InlineData("-2.000000", -2_000_000)]
    public void ParsesTimestamps(string text, long expected)
    {
        // 通过完整行验证，间接覆盖时间戳解析
        using var file = new TempAscFile($"   {text} 1  123 Rx d 0\n");
        using var index = AschParser.Build(file.Path);
        Assert.Equal(expected, index.TimestampsUs[0]);
    }

    [Fact]
    public void ReportProgressCompletesAtOne()
    {
        using var file = new TempAscFile(SampleLog.Text);
        var progress = new CaptureProgress();
        using var index = AschParser.Build(file.Path, progress: progress);

        Assert.Equal(5, index.Count);
        Assert.Contains(1d, progress.Values);
    }

    private sealed class CaptureProgress : IProgress<double>
    {
        public List<double> Values { get; } = new();
        public void Report(double value) => Values.Add(value);
    }
}
