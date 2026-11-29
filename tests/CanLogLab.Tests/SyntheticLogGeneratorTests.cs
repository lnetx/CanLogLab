using CanLogLab.Core;

namespace CanLogLab.Tests;

public class SyntheticLogGeneratorTests
{
    [Fact]
    public void GeneratesParseableLog()
    {
        using var file = new TempAscFile(string.Empty);
        SyntheticLogGenerator.Generate(file.Path, 5_000, seed: 7, markerPeriod: 1_000);

        using var index = AschParser.Build(file.Path);

        Assert.Equal(5_000, index.Count);
        Assert.All(Enumerable.Range(0, index.Count - 1), row =>
            Assert.True(index.TimestampsUs[row] <= index.TimestampsUs[row + 1]));
        Assert.Contains(index.Ids.ToArray(), id => id == 0x18DAF1F0u);
    }

    [Fact]
    public void MarkerFramesCarryKnownPayload()
    {
        using var file = new TempAscFile(string.Empty);
        SyntheticLogGenerator.Generate(file.Path, 4_000, seed: 11, markerPeriod: 1_000);

        using var index = AschParser.Build(file.Path);
        int[] markers = FrameQuery.ByPayload(SyntheticLogGenerator.MarkerPayload).Execute(index)!;

        Assert.Equal(3, markers.Length);
        Assert.All(markers, row => Assert.Equal(0x18DAF1F0u, index.Ids[row]));
    }

    [Fact]
    public void GeneratedFileIsDeterministicForSameSeed()
    {
        using var first = new TempAscFile(string.Empty);
        using var second = new TempAscFile(string.Empty);

        SyntheticLogGenerator.Generate(first.Path, 200, seed: 42, markerPeriod: 0);
        SyntheticLogGenerator.Generate(second.Path, 200, seed: 42, markerPeriod: 0);

        Assert.Equal(File.ReadAllBytes(first.Path), File.ReadAllBytes(second.Path));
    }
}
