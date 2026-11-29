using CanLogLab.Core;

namespace CanLogLab.Tests;

public class AschFormatTests
{
    [Theory]
    [InlineData(0, "0.000000")]
    [InlineData(1, "0.000001")]
    [InlineData(1_234_567, "1.234567")]
    [InlineData(-500, "-0.000500")]
    public void FormatsTimestamps(long micros, string expected)
    {
        Assert.Equal(expected, AschFormat.FormatTimestamp(micros));
    }

    [Theory]
    [InlineData(0x123u, false, "123")]
    [InlineData(0x18FEF100u, true, "18FEF100x")]
    public void FormatsIds(uint id, bool extended, string expected)
    {
        Assert.Equal(expected, AschFormat.FormatId(id, extended));
    }

    [Fact]
    public void FormatsPayload()
    {
        Assert.Equal(string.Empty, AschFormat.FormatData(ReadOnlySpan<byte>.Empty));
        Assert.Equal("00", AschFormat.FormatData(new byte[] { 0 }));
        Assert.Equal("00 0F 10 FF", AschFormat.FormatData(new byte[] { 0x00, 0x0F, 0x10, 0xFF }));
    }
}
