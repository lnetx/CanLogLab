namespace CanLogLab.Core;

public enum PayloadMode
{
    /// <summary>payload 存在内存里的 ulong 列（每帧 8 字节，性能最好）。</summary>
    Inline,
    /// <summary>只存行偏移，payload 从原文件按需读取（内存最省，滚动时有 IO）。</summary>
    LazyFile,
}

/// <summary>
/// 列式 CAN 日志索引。所有字段按列存储为定长数组，不产生每帧对象。
/// 3000 万帧时：时间戳 8B + ID 4B + DLC 1B + 通道 1B + 标志 1B = 15B/帧（约 450MB），
/// Inline 模式再加 8B/帧（约 240MB）；LazyFile 模式用一个 8B 行偏移代替 payload。
/// </summary>
public sealed class CanLogIndex : IDisposable
{
    // Inline 模式的 payload 布局：
    //   每帧前 8 字节按小端打包进 _payloadQwords[row]；
    //   若某帧 Dlc > 8，剩余 Dlc-8 字节顺序追加到 _payloadExtraArena，
    //   _payloadExtraOffsets[row] 记录它在 arena 中的起点（-1 表示该帧没有额外字节）。
    //   只有在文件中第一次出现 Dlc > 8 时才会创建后两个数组，纯经典 CAN 日志不付这份开销。
    private readonly ChunkedArray<ulong>? _payloadQwords;
    private readonly ChunkedArray<long>? _payloadExtraOffsets;
    private readonly ChunkedArray<byte>? _payloadExtraArena;

    // LazyFile 模式：payload 不驻留，只保留每帧的行偏移，按需从原文件解码。
    private readonly LazyLinePayloadReader? _lazyReader;

    internal CanLogIndex(
        string filePath,
        PayloadMode mode,
        ChunkedArray<long> timestampsUs,
        ChunkedArray<uint> ids,
        ChunkedArray<byte> dlc,
        ChunkedArray<byte> channels,
        ChunkedArray<byte> flags,
        ChunkedArray<ulong>? payloadQwords,
        ChunkedArray<long>? payloadExtraOffsets,
        ChunkedArray<byte>? payloadExtraArena,
        ChunkedArray<long>? lineOffsets)
    {
        FilePath = filePath;
        Mode = mode;
        TimestampsUs = timestampsUs;
        Ids = ids;
        Dlc = dlc;
        Channels = channels;
        Flags = flags;
        _payloadQwords = payloadQwords;
        _payloadExtraOffsets = payloadExtraOffsets;
        _payloadExtraArena = payloadExtraArena;

        // 所有列共用同一个行数；构造完成后索引视为不可变，可被多个线程并发读取。
        Count = timestampsUs.Count;
        if (mode == PayloadMode.LazyFile && lineOffsets is not null && Count > 0)
        {
            _lazyReader = new LazyLinePayloadReader(filePath, lineOffsets);
        }
    }

    public string FilePath { get; }
    public PayloadMode Mode { get; }
    public int Count { get; }
    public ChunkedArray<long> TimestampsUs { get; }
    public ChunkedArray<uint> Ids { get; }
    public ChunkedArray<byte> Dlc { get; }
    public ChunkedArray<byte> Channels { get; }
    public ChunkedArray<byte> Flags { get; }

    public bool IsExtended(int row) => (Flags[row] & (byte)CanFrameFlags.Extended) != 0;
    public bool IsTx(int row) => (Flags[row] & (byte)CanFrameFlags.Tx) != 0;
    public bool IsRemote(int row) => (Flags[row] & (byte)CanFrameFlags.Remote) != 0;
    public bool IsFd(int row) => (Flags[row] & (byte)CanFrameFlags.Fd) != 0;

    public string FormatId(int row) => AschFormat.FormatId(Ids[row], IsExtended(row));

    public string DirectionText(int row) => IsTx(row) ? "Tx" : "Rx";

    /// <summary>把某一行的 payload 复制到 destination，返回实际写入的字节数。</summary>
    /// <remarks>
    /// Inline：先展开 qword 中的前 8 字节，Dlc &gt; 8 时再从 arena 追加剩余字节。
    /// LazyFile：定位到该行的文件偏移，重新解析该行并抽取数据字节。
    /// destination 小于 Dlc 时只写入前 destination.Length 字节。
    /// </remarks>
    public int GetPayload(int row, Span<byte> destination)
    {
        if ((uint)row >= (uint)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(row));
        }

        int dlc = Dlc[row];
        if (dlc == 0)
        {
            return 0;
        }

        int limit = Math.Min(dlc, destination.Length);
        if (_payloadQwords is not null)
        {
            ulong qword = _payloadQwords[row];
            int inlineBytes = Math.Min(limit, 8);
            for (int i = 0; i < inlineBytes; i++)
            {
                destination[i] = (byte)(qword >> (i * 8));
            }

            if (dlc > 8 && _payloadExtraOffsets is not null && _payloadExtraArena is not null)
            {
                long offset = _payloadExtraOffsets[row];
                if (offset >= 0)
                {
                    int extraLength = Math.Min(limit - 8, dlc - 8);
                    if (extraLength > 0)
                    {
                        _payloadExtraArena.CopyTo(checked((int)offset), destination.Slice(8, extraLength));
                    }
                }
            }
            return limit;
        }

        return _lazyReader?.ReadPayload(row, destination[..limit]) ?? 0;
    }

    public string FormatPayload(int row)
    {
        Span<byte> buffer = stackalloc byte[64];
        int length = GetPayload(row, buffer);
        return AschFormat.FormatData(buffer[..length]);
    }

    public bool PayloadContains(int row, ReadOnlySpan<byte> pattern)
    {
        if (pattern.IsEmpty)
        {
            return true;
        }

        Span<byte> buffer = stackalloc byte[64];
        int length = GetPayload(row, buffer);
        return buffer[..length].IndexOf(pattern) >= 0;
    }

    /// <summary>索引本身占用的托管内存（含 inline payload 与溢出 payload）。</summary>
    /// <remarks>
    /// 只统计列数组的逻辑字节数，不含少量数组头（每 1M 元素一个块，可忽略）。
    /// 可用 IndexBytes / Count 核对实际每帧成本是否接近设计值。
    /// </remarks>
    public long IndexBytes
    {
        get
        {
            long bytes = TimestampsUs.Bytes + Ids.Bytes + Dlc.Bytes + Channels.Bytes + Flags.Bytes;
            if (_payloadQwords is not null)
            {
                bytes += _payloadQwords.Bytes;
            }
            if (_payloadExtraOffsets is not null)
            {
                bytes += _payloadExtraOffsets.Bytes;
            }
            if (_payloadExtraArena is not null)
            {
                bytes += _payloadExtraArena.Bytes;
            }
            if (_lazyReader is not null)
            {
                bytes += _lazyReader.LineOffsets.Bytes;
            }
            return bytes;
        }
    }

    /// <summary>
    /// 释放 LazyFile 的文件句柄并清空所有块引用。
    /// 注意：调用前必须先让 UI 释放 ItemsSource / 自绘控件的引用，
    /// 否则残留的 CanFrameRow 再访问索引会读到已清空的块。
    /// </summary>
    public void Dispose()
    {
        _lazyReader?.Dispose();
        _payloadQwords?.Clear();
        _payloadExtraOffsets?.Clear();
        _payloadExtraArena?.Clear();
        TimestampsUs.Clear();
        Ids.Clear();
        Dlc.Clear();
        Channels.Clear();
        Flags.Clear();
    }
}
