using System.Collections;
using System.Globalization;

namespace CanLogLab.Core;

/// <summary>
/// 过滤条件。对列式索引做一次线性扫描，产出原始行号数组（int[]），
/// 而不是从文件重新解析、也不是 LINQ 逐条装箱。
/// </summary>
public sealed class FrameQuery
{
    public static readonly FrameQuery Empty = new();

    public uint? Id { get; init; }

    /// <summary>ID 掩码，默认全匹配。例如掩码 0x1FFFFF00 可做前缀/网段过滤。</summary>
    public uint IdMask { get; init; } = 0xFFFF_FFFF;

    public byte? Channel { get; init; }

    public bool? IsTx { get; init; }

    public bool? IsExtended { get; init; }

    public byte[]? PayloadContains { get; init; }

    public long? FromUs { get; init; }

    public long? ToUs { get; init; }

    public bool IsEmpty =>
        Id is null &&
        Channel is null &&
        IsTx is null &&
        IsExtended is null &&
        PayloadContains is null &&
        FromUs is null &&
        ToUs is null;

    public bool Matches(CanLogIndex index, int row)
    {
        if (!MatchesScalar(index, row))
        {
            return false;
        }
        if (PayloadContains is { Length: > 0 } pattern && !index.PayloadContains(row, pattern))
        {
            return false;
        }
        return true;
    }

    internal bool MatchesScalar(CanLogIndex index, int row)
    {
        if (Id is uint id && (index.Ids[row] & IdMask) != (id & IdMask))
        {
            return false;
        }
        if (Channel is byte channel && index.Channels[row] != channel)
        {
            return false;
        }
        if (IsTx is bool isTx && index.IsTx(row) != isTx)
        {
            return false;
        }
        if (IsExtended is bool isExtended && index.IsExtended(row) != isExtended)
        {
            return false;
        }
        if (FromUs is long from && index.TimestampsUs[row] < from)
        {
            return false;
        }
        if (ToUs is long to && index.TimestampsUs[row] > to)
        {
            return false;
        }
        return true;
    }

    /// <summary>返回匹配的原始行号；无过滤条件时返回 null（表示全量视图）。</summary>
    /// <remarks>
    /// 结果始终保持原始行号升序；调用方不应该对返回数组排序或修改。
    /// 仅内联 payload 会走内存扫描，LazyFile 的 payload 条件会改为顺序扫文件。
    /// </remarks>
    public int[]? Execute(CanLogIndex index, CancellationToken cancellationToken = default)
    {
        if (IsEmpty)
        {
            return null;
        }

        if (PayloadContains is { Length: > 0 } pattern)
        {
            // Lazy 模式下逐行随机读文件会非常慢（每行一次 IO）。
            // 改成一次顺序扫描文件，解析的同时做 payload 匹配。
            return index.Mode == PayloadMode.LazyFile
                ? LazyPayloadScanner.Search(index, this, pattern, cancellationToken)
                : ScanPayloadInMemory(index, pattern, cancellationToken);
        }

        return ScanScalar(index, cancellationToken);
    }

    /// <summary>
    /// 把过滤结果转成按原始行号索引的位图，供 UI 高亮使用（每行 1 bit）。
    /// 无过滤条件时全量置位。
    /// </summary>
    public BitArray ExecuteMask(CanLogIndex index, CancellationToken cancellationToken = default)
    {
        var mask = new BitArray(index.Count);
        int[]? rows = Execute(index, cancellationToken);
        if (rows is null)
        {
            mask.SetAll(true);
            return mask;
        }
        foreach (int row in rows)
        {
            mask[row] = true;
        }
        return mask;
    }

    /// <summary>
    /// 标量条件扫描。为最常见的一两种条件提供专用紧循环：
    /// 逐行调用带多个可空分支的 MatchesScalar 会明显更慢。
    /// </summary>
    private int[] ScanScalar(CanLogIndex index, CancellationToken cancellationToken)
    {
        int total = index.Count;
        bool idOnly = Id is not null && Channel is null && IsTx is null && IsExtended is null && FromUs is null && ToUs is null;
        bool channelOnly = Id is null && Channel is not null && IsTx is null && IsExtended is null && FromUs is null && ToUs is null;
        bool timeOnly = Id is null && Channel is null && IsTx is null && IsExtended is null && (FromUs is not null || ToUs is not null);
        bool idAndChannel = Id is not null && Channel is not null && IsTx is null && IsExtended is null && FromUs is null && ToUs is null;

        if (idOnly)
        {
            return ScanIds(index, Id!.Value, IdMask, cancellationToken);
        }
        if (channelOnly)
        {
            return ScanChannels(index, Channel!.Value, cancellationToken);
        }
        if (timeOnly)
        {
            return ScanTimestamps(index, FromUs, ToUs, cancellationToken);
        }
        if (idAndChannel)
        {
            return ScanIdsAndChannels(index, Id!.Value, IdMask, Channel!.Value, cancellationToken);
        }

        var acc = new RowAccumulator(total);
        for (int row = 0; row < total; row++)
        {
            if (MatchesScalar(index, row))
            {
                acc.Add(row);
            }
            if ((row & 0xFFFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        return acc.ToArray();
    }

    private static int[] ScanIds(CanLogIndex index, uint id, uint mask, CancellationToken cancellationToken)
    {
        // 按块取 Span 扫描：连续内存 + 无逐元素 ChunkedArray 索引器开销。
        var ids = index.Ids;
        uint target = id & mask;
        var acc = new RowAccumulator(index.Count);
        for (int chunk = 0; chunk < ids.ChunkCount; chunk++)
        {
            var span = ids.GetChunkSpan(chunk);
            int baseRow = chunk << ChunkedArray<uint>.ChunkShift;
            for (int i = 0; i < span.Length; i++)
            {
                if ((span[i] & mask) == target)
                {
                    acc.Add(baseRow + i);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        return acc.ToArray();
    }

    private static int[] ScanChannels(CanLogIndex index, byte channel, CancellationToken cancellationToken)
    {
        var channels = index.Channels;
        var acc = new RowAccumulator(index.Count);
        for (int chunk = 0; chunk < channels.ChunkCount; chunk++)
        {
            var span = channels.GetChunkSpan(chunk);
            int baseRow = chunk << ChunkedArray<byte>.ChunkShift;
            for (int i = 0; i < span.Length; i++)
            {
                if (span[i] == channel)
                {
                    acc.Add(baseRow + i);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        return acc.ToArray();
    }

    private static int[] ScanIdsAndChannels(CanLogIndex index, uint id, uint mask, byte channel, CancellationToken cancellationToken)
    {
        var ids = index.Ids;
        var channels = index.Channels;
        uint target = id & mask;
        var acc = new RowAccumulator(index.Count);
        for (int chunk = 0; chunk < ids.ChunkCount; chunk++)
        {
            var idSpan = ids.GetChunkSpan(chunk);
            var channelSpan = channels.GetChunkSpan(chunk);
            int baseRow = chunk << ChunkedArray<uint>.ChunkShift;
            for (int i = 0; i < idSpan.Length; i++)
            {
                if ((idSpan[i] & mask) == target && channelSpan[i] == channel)
                {
                    acc.Add(baseRow + i);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        return acc.ToArray();
    }

    private static int[] ScanTimestamps(CanLogIndex index, long? from, long? to, CancellationToken cancellationToken)
    {
        var timestamps = index.TimestampsUs;
        long min = from ?? long.MinValue;
        long max = to ?? long.MaxValue;
        var acc = new RowAccumulator(index.Count);
        for (int chunk = 0; chunk < timestamps.ChunkCount; chunk++)
        {
            var span = timestamps.GetChunkSpan(chunk);
            int baseRow = chunk << ChunkedArray<long>.ChunkShift;
            for (int i = 0; i < span.Length; i++)
            {
                long value = span[i];
                if (value >= min && value <= max)
                {
                    acc.Add(baseRow + i);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        return acc.ToArray();
    }

    private int[] ScanPayloadInMemory(CanLogIndex index, ReadOnlySpan<byte> pattern, CancellationToken cancellationToken)
    {
        int total = index.Count;
        var acc = new RowAccumulator(total);
        for (int row = 0; row < total; row++)
        {
            if (MatchesScalar(index, row) && index.PayloadContains(row, pattern))
            {
                acc.Add(row);
            }
            if ((row & 0xFFFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        return acc.ToArray();
    }

    /// <summary>
    /// 单遍收集命中行号。初始容量按总行数的 1/16 估算（上限 1M），
    /// 满了按 2 倍扩容；避免用 List&lt;int&gt; 带来的封装/装箱和双倍峰值。
    /// </summary>
    private struct RowAccumulator
    {
        private int[] _buffer;

        public RowAccumulator(int expectedTotal)
        {
            _buffer = new int[Math.Clamp(expectedTotal / 16, 16, 1 << 20)];
        }

        public int Count { get; private set; }

        public void Add(int row)
        {
            if (Count == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }
            _buffer[Count++] = row;
        }

        public int[] ToArray()
        {
            if (Count == 0)
            {
                return Array.Empty<int>();
            }
            if (Count != _buffer.Length)
            {
                Array.Resize(ref _buffer, Count);
            }
            return _buffer;
        }
    }

    public static FrameQuery ById(uint id, uint mask = 0xFFFF_FFFF) => new() { Id = id, IdMask = mask };

    public static FrameQuery ByPayload(params byte[] pattern) => new() { PayloadContains = pattern };

    public override string ToString()
    {
        var parts = new List<string>();
        if (Id is uint id)
        {
            parts.Add($"id=0x{(id & IdMask):X}/0x{IdMask:X}");
        }
        if (Channel is byte ch)
        {
            parts.Add($"ch={ch}");
        }
        if (IsTx is bool tx)
        {
            parts.Add(tx ? "dir=Tx" : "dir=Rx");
        }
        if (IsExtended is bool ext)
        {
            parts.Add(ext ? "ext" : "std");
        }
        if (PayloadContains is { Length: > 0 } payload)
        {
            parts.Add($"data~{AschFormat.FormatData(payload)}");
        }
        if (FromUs is long from)
        {
            parts.Add($"from={AschFormat.FormatTimestamp(from)}");
        }
        if (ToUs is long to)
        {
            parts.Add($"to={AschFormat.FormatTimestamp(to)}");
        }
        return parts.Count == 0 ? "<empty>" : string.Join(" ", parts);
    }
}
