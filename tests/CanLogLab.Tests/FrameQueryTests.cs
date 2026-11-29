using System.Collections;
using CanLogLab.Core;

namespace CanLogLab.Tests;

public class FrameQueryTests
{
    private static FrameQueryResult LoadSample()
    {
        var file = new TempAscFile(SampleLog.Text);
        var index = AschParser.Build(file.Path);
        return new FrameQueryResult(file, index);
    }

    [Fact]
    public void EmptyQueryReturnsNull()
    {
        using var sample = LoadSample();
        Assert.Null(FrameQuery.Empty.Execute(sample.Index));
        Assert.True(FrameQuery.Empty.IsEmpty);
    }

    [Fact]
    public void FiltersById()
    {
        using var sample = LoadSample();

        Assert.Equal(new[] { 0, 4 }, FrameQuery.ById(0x18FEF100).Execute(sample.Index));
        Assert.Equal(new[] { 3 }, FrameQuery.ById(0x18FF50E5).Execute(sample.Index));
    }

    [Fact]
    public void FiltersByIdMask()
    {
        using var sample = LoadSample();

        var query = FrameQuery.ById(0x18FE0000, 0x1FFF0000);

        Assert.Equal(new[] { 0, 4 }, query.Execute(sample.Index));
    }

    [Fact]
    public void FiltersByChannelDirectionAndFrameType()
    {
        using var sample = LoadSample();

        Assert.Equal(new[] { 1, 3 }, new FrameQuery { Channel = 2 }.Execute(sample.Index));
        Assert.Equal(new[] { 1, 3 }, new FrameQuery { IsTx = true }.Execute(sample.Index));
        Assert.Equal(new[] { 0, 3, 4 }, new FrameQuery { IsExtended = true }.Execute(sample.Index));
    }

    [Fact]
    public void FiltersByPayloadPattern()
    {
        using var sample = LoadSample();

        var query = FrameQuery.ByPayload(0xDE, 0xAD, 0xBE, 0xEF);

        Assert.Equal(new[] { 3 }, query.Execute(sample.Index));
    }

    [Fact]
    public void FiltersByTimeRangeInclusive()
    {
        using var sample = LoadSample();

        var query = new FrameQuery { FromUs = 2_500, ToUs = 4_000 };

        Assert.Equal(new[] { 1, 2, 3 }, query.Execute(sample.Index));
    }

    [Fact]
    public void CombinesConditions()
    {
        using var sample = LoadSample();

        var query = new FrameQuery { Channel = 2, IsTx = true };

        Assert.Equal(new[] { 1, 3 }, query.Execute(sample.Index));
        Assert.Equal(new[] { 3 }, FrameQuery.ById(0x18FF50E5).Execute(sample.Index));
    }

    [Fact]
    public void ReturnsEmptyArrayWhenNothingMatches()
    {
        using var sample = LoadSample();

        Assert.Empty(FrameQuery.ById(0x7FF).Execute(sample.Index)!);
    }

    [Fact]
    public void BuildsHighlightMask()
    {
        using var sample = LoadSample();

        BitArray mask = FrameQuery.ByPayload(0xDE).ExecuteMask(sample.Index);

        Assert.Equal(sample.Index.Count, mask.Length);
        Assert.True(mask[3]);
        Assert.False(mask[0]);
    }

    [Fact]
    public void LazyModeSupportsPayloadFiltering()
    {
        using var file = new TempAscFile(SampleLog.Text);
        using var index = AschParser.Build(file.Path, PayloadMode.LazyFile);

        Assert.Equal(new[] { 3 }, FrameQuery.ByPayload(0xDE, 0xAD, 0xBE, 0xEF).Execute(index));
        Assert.Equal(new[] { 4 }, FrameQuery.ByPayload(0x99).Execute(index));
    }

    [Fact]
    public void MatchesAgreesWithExecute()
    {
        using var sample = LoadSample();
        var query = new FrameQuery { IsTx = true, FromUs = 2_000 };

        var rows = query.Execute(sample.Index)!;
        for (int row = 0; row < sample.Index.Count; row++)
        {
            Assert.Equal(rows.Contains(row), query.Matches(sample.Index, row));
        }
    }

    private sealed class FrameQueryResult : IDisposable
    {
        public FrameQueryResult(TempAscFile file, CanLogIndex index)
        {
            File = file;
            Index = index;
        }

        public TempAscFile File { get; }
        public CanLogIndex Index { get; }

        public void Dispose()
        {
            Index.Dispose();
            File.Dispose();
        }
    }
}
