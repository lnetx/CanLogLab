using System.Collections;
using CanLogLab.Core;

namespace CanLogLab.Tests;

public class FrameVirtualListTests : IDisposable
{
    private readonly TempAscFile _file;
    private readonly CanLogIndex _index;

    public FrameVirtualListTests()
    {
        _file = new TempAscFile(SampleLog.Text);
        _index = AschParser.Build(_file.Path);
    }

    public void Dispose()
    {
        _index.Dispose();
        _file.Dispose();
    }

    [Fact]
    public void IdentityViewExposesAllRows()
    {
        var list = new FrameVirtualList(_index);

        Assert.Equal(5, list.Count);
        Assert.Equal(0x18FEF100u, _index.Ids[list.GetOriginalRow(0)]);
        Assert.Equal("0.001000", list[0].Time);
        Assert.Equal("99 88", list[4].Data);
        Assert.False(list[0].IsHighlighted);
    }

    [Fact]
    public void FilteredViewMapsBackToOriginalRows()
    {
        int[] rows = FrameQuery.ById(0x18FEF100).Execute(_index)!;
        var list = new FrameVirtualList(_index, rows);

        Assert.Equal(2, list.Count);
        Assert.Equal(0, list.GetOriginalRow(0));
        Assert.Equal(4, list.GetOriginalRow(1));
        Assert.Equal("99 88", list[1].Data);
    }

    [Fact]
    public void HighlightBitsAreAppliedPerOriginalRow()
    {
        var highlight = new BitArray(_index.Count);
        highlight[3] = true;

        var list = new FrameVirtualList(_index, rows: new[] { 3 }, highlight: highlight);

        Assert.True(list[0].IsHighlighted);
        Assert.False(new FrameVirtualList(_index)[3].IsHighlighted);
    }

    [Fact]
    public void SupportsNonGenericListAccessUsedByWpf()
    {
        System.Collections.IList list = new FrameVirtualList(_index);

        Assert.True(list.IsFixedSize);
        Assert.True(list.IsReadOnly);
        Assert.Equal(5, list.Count);

        var row = Assert.IsType<CanFrameRow>(list[1]);
        Assert.Equal("123", row.Id);
        Assert.Equal("Tx", row.Direction);

        Assert.Throws<NotSupportedException>(() => list.Add(new object()));
        Assert.Throws<NotSupportedException>(() => list.RemoveAt(0));
        Assert.Throws<NotSupportedException>(() => list[0] = new object());
    }

    [Fact]
    public void EnumeratorWalksOnlyView()
    {
        int[] rows = new[] { 1, 3 };
        var list = new FrameVirtualList(_index, rows);

        var seen = list.Select(row => row.RowNumber).ToArray();

        Assert.Equal(rows, seen);
        Assert.Equal(2, list.Count(row => row.IsHighlighted == false));
    }

    [Fact]
    public void ThrowsOnInvalidHighlightLength()
    {
        Assert.Throws<ArgumentException>(() => new FrameVirtualList(_index, highlight: new BitArray(2)));
    }

    [Fact]
    public void IndexerIsBoundedByCount()
    {
        var list = new FrameVirtualList(_index);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = list[5]);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = list[-1]);
    }

    [Fact]
    public void IndexOfUsesRowIdentityWithoutScanning()
    {
        var list = new FrameVirtualList(_index);
        var row = list[3];

        Assert.Equal(3, list.IndexOf(row));
        Assert.True(((ICollection<CanFrameRow>)list).Contains(row));

        // 同一原始行但由别的视图创建的实例，不能误判
        Assert.Equal(-1, list.IndexOf(new CanFrameRow(_index, 3)));
        Assert.Equal(-1, list.IndexOf(null!));
    }

    [Fact]
    public void IndexOfMapsFilteredViewPosition()
    {
        var list = new FrameVirtualList(_index, new[] { 3, 4 });

        Assert.Equal(0, list.IndexOf(list[0]));
        Assert.Equal(1, list.IndexOf(list[1]));
        Assert.Equal(3, list[0].RowNumber);
    }
}
