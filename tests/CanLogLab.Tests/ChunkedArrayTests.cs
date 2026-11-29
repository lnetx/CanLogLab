using CanLogLab.Core;

namespace CanLogLab.Tests;

public class ChunkedArrayTests
{
    [Fact]
    public void StoresValuesAcrossChunkBoundaries()
    {
        const int count = ChunkedArray<int>.ChunkSize + 5;
        var builder = new ChunkedBuilder<int>();
        for (int i = 0; i < count; i++)
        {
            builder.Add(i);
        }

        var array = builder.Build();

        Assert.Equal(count, array.Count);
        Assert.Equal(2, array.ChunkCount);
        Assert.Equal(0, array[0]);
        Assert.Equal(ChunkedArray<int>.ChunkMask, array[ChunkedArray<int>.ChunkMask]);
        Assert.Equal(ChunkedArray<int>.ChunkSize, array[ChunkedArray<int>.ChunkSize]);
        Assert.Equal(count - 1, array[count - 1]);
    }

    [Fact]
    public void TrimsLastChunkButReportsLogicalCount()
    {
        var builder = new ChunkedBuilder<long>();
        builder.Add(1);
        builder.Add(2);

        var array = builder.Build();

        Assert.Equal(2, array.Count);
        Assert.Equal(2, array.GetChunk(0).Length);
        Assert.Equal(2 * sizeof(long), array.Bytes);
        Assert.Equal(new long[] { 1, 2 }, array.ToArray());
    }

    [Fact]
    public void EmptyBuilderProducesEmptyArray()
    {
        var array = new ChunkedBuilder<double>().Build();
        Assert.Equal(0, array.Count);
        Assert.Equal(0, array.ChunkCount);
        Assert.Empty(array.ToArray());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10)]
    public void OutOfRangeIndexThrows(int index)
    {
        var builder = new ChunkedBuilder<byte>();
        for (int i = 0; i < 10; i++)
        {
            builder.Add((byte)i);
        }
        var array = builder.Build();

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = array[index]);
        Assert.Throws<ArgumentOutOfRangeException>(() => array[index] = 1);
    }

    [Fact]
    public void SpanViewIsLimitedToLogicalCount()
    {
        var builder = new ChunkedBuilder<byte>();
        for (int i = 0; i < 7; i++)
        {
            builder.Add((byte)i);
        }

        var span = builder.Build().GetChunkSpan(0);

        Assert.Equal(7, span.Length);
        Assert.Equal(6, span[6]);
    }

    [Fact]
    public void CopyToCanCrossChunkBoundary()
    {
        const int count = ChunkedArray<byte>.ChunkSize + 10;
        var builder = new ChunkedBuilder<byte>();
        for (int i = 0; i < count; i++)
        {
            builder.Add((byte)(i & 0xFF));
        }
        var array = builder.Build();

        Span<byte> destination = stackalloc byte[6];
        int start = ChunkedArray<byte>.ChunkSize - 3;
        array.CopyTo(start, destination);

        for (int i = 0; i < destination.Length; i++)
        {
            Assert.Equal((byte)((start + i) & 0xFF), destination[i]);
        }
    }
}
