using System.Buffers;
using System.Buffers.Text;
using System.Globalization;

namespace CanLogLab.Core;

/// <summary>
/// ASC 文本日志的列式索引构建器。逐块读取字节流，在 Span 上解析，
/// 全程不产生每行字符串，3GB 文件也不会出现 GC 抖动。
/// </summary>
public static class AschParser
{
    // 每次从文件读 4 MB。块越大系统调用越少，但解析一行的 Span 生命周期仅限于循环体。
    private const int ReadBufferSize = 4 << 20;

    /// <summary>
    /// 一次顺序扫描构建列式索引。
    /// </summary>
    /// <param name="filePath">ASC/ASCH 文本日志。</param>
    /// <param name="mode">
    /// Inline：payload 驻留内存（前 8 字节内联，超出部分放 arena）；
    /// LazyFile：只记录每帧行偏移，payload 显示时再读。
    /// </param>
    /// <param name="progress">按字节进度上报，回调可能在工作线程执行。</param>
    /// <param name="cancellationToken">每行检查，可取消。</param>
    /// <remarks>
    /// 无法识别的行（文件头、SV/Statistic/Diag、错误帧等）会被静默跳过，
    /// 不会进入索引，也不会为它们分配内存。
    /// </remarks>
    public static CanLogIndex Build(
        string filePath,
        PayloadMode mode = PayloadMode.Inline,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        var timestamps = new ChunkedBuilder<long>();
        var ids = new ChunkedBuilder<uint>();
        var dlcs = new ChunkedBuilder<byte>();
        var channels = new ChunkedBuilder<byte>();
        var flags = new ChunkedBuilder<byte>();
        var payloadQwords = mode == PayloadMode.Inline ? new ChunkedBuilder<ulong>() : null;
        ChunkedBuilder<long>? payloadExtraOffsets = null;
        ChunkedBuilder<byte>? payloadExtraArena = null;
        var lineOffsets = mode == PayloadMode.LazyFile ? new ChunkedBuilder<long>() : null;

        long fileLength = new FileInfo(filePath).Length;
        int row = 0;
        long lastProgressPosition = 0;

        using (var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            ReadBufferSize,
            FileOptions.SequentialScan))
        {
            var reader = new LineReader(stream, ReadBufferSize);
            // 64 字节 CAN FD 帧 = 9 个头部 token + 64 个数据 token，再留出信号解码列的余量。
            Span<Range> tokens = stackalloc Range[160];
            // 长 payload 的复用缓冲，避免在循环里反复 stackalloc。
            Span<byte> extraBuffer = stackalloc byte[64];

            while (reader.TryReadLine(out var line, out long lineOffset))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!LineParser.TryParse(line, tokens, out var frame, out int tokenCount))
                {
                    continue;
                }

                timestamps.Add(frame.TimestampUs);
                ids.Add(frame.Id);
                dlcs.Add(frame.Dlc);
                channels.Add(frame.Channel);
                flags.Add((byte)frame.Flags);

                if (payloadQwords is not null)
                {
                    // 只解析到 min(Dlc, 8) 个字节并打包进 ulong；更长的部分交给 arena。
                    int dataStart = frame.DataTokenIndex;
                    int dataCount = frame.DataTokenCount;
                    ulong qword = 0;
                    int inlineCount = Math.Min(dataCount, Math.Min(8, (int)frame.Dlc));
                    for (int i = 0; i < inlineCount; i++)
                    {
                        if (!LineParser.TryParseHexByte(line[tokens[dataStart + i]], out byte value))
                        {
                            break;
                        }
                        qword |= (ulong)value << (i * 8);
                    }
                    payloadQwords.Add(qword);

                    if (frame.Dlc > 8)
                    {
                        // 第一次遇到 FD/长 payload 时，为之前的行补 -1 偏移
                        if (payloadExtraOffsets is null)
                        {
                            payloadExtraOffsets = new ChunkedBuilder<long>();
                            for (int previous = 0; previous < row; previous++)
                            {
                                payloadExtraOffsets.Add(-1);
                            }
                        }
                        payloadExtraArena ??= new ChunkedBuilder<byte>();

                        int extraLength = frame.Dlc - 8;
                        extraBuffer[..extraLength].Clear();
                        int copy = Math.Max(0, Math.Min(extraLength, dataCount - 8));
                        for (int i = 0; i < copy; i++)
                        {
                            if (!LineParser.TryParseHexByte(line[tokens[dataStart + 8 + i]], out byte value))
                            {
                                break;
                            }
                            extraBuffer[i] = value;
                        }

                        payloadExtraOffsets.Add(payloadExtraArena.Count);
                        payloadExtraArena.AddRange(extraBuffer[..extraLength]);
                    }
                    else if (payloadExtraOffsets is not null)
                    {
                        payloadExtraOffsets.Add(-1);
                    }
                }

                lineOffsets?.Add(lineOffset);
                row++;

                if (progress is not null && reader.Position - lastProgressPosition > (16 << 20))
                {
                    lastProgressPosition = reader.Position;
                    progress.Report(fileLength == 0 ? 1d : Math.Min(1d, (double)reader.Position / fileLength));
                }
            }
        }

        progress?.Report(1d);

        return new CanLogIndex(
            filePath,
            mode,
            timestamps.Build(),
            ids.Build(),
            dlcs.Build(),
            channels.Build(),
            flags.Build(),
            payloadQwords?.Build(),
            payloadExtraOffsets?.Build(),
            payloadExtraArena?.Build(),
            lineOffsets?.Build());
    }
}

internal struct FrameLineData
{
    public long TimestampUs;
    public uint Id;
    public byte Dlc;
    public byte Channel;
    public CanFrameFlags Flags;
    /// <summary>payload 第一个字节所在的 token 下标。</summary>
    public int DataTokenIndex;
    /// <summary>可用于解析的 payload token 数。</summary>
    public int DataTokenCount;
}

internal static class LineParser
{
    public static int Tokenize(ReadOnlySpan<byte> line, Span<Range> tokens)
    {
        int count = 0;
        int i = 0;
        while (i < line.Length && count < tokens.Length)
        {
            while (i < line.Length && (line[i] == (byte)' ' || line[i] == (byte)'\t'))
            {
                i++;
            }
            if (i >= line.Length)
            {
                break;
            }
            int start = i;
            while (i < line.Length && line[i] != (byte)' ' && line[i] != (byte)'\t')
            {
                i++;
            }
            tokens[count++] = new Range(start, i);
        }
        return count;
    }

    public static bool TryParse(ReadOnlySpan<byte> line, Span<Range> tokens, out FrameLineData frame, out int tokenCount)
    {
        frame = default;
        tokenCount = Tokenize(line, tokens);
        if (tokenCount < 6)
        {
            return false;
        }

        // Vector CANoe 的 CAN FD 行：
        // <time> CANFD <channel> <dir> <id> <brs> <esi> <dlcCodeHex> <byteCount> <data...> <decoded...>
        if (tokenCount >= 10 && TokenEquals(line[tokens[1]], "CANFD"))
        {
            return TryParseCanFd(line, tokens, tokenCount, out frame);
        }

        return TryParseClassic(line, tokens, tokenCount, out frame);
    }

    private static bool TryParseClassic(ReadOnlySpan<byte> line, Span<Range> tokens, int tokenCount, out FrameLineData frame)
    {
        frame = default;

        var type = line[tokens[4]];
        if (type.Length != 1)
        {
            return false;
        }

        byte typeChar = type[0];
        bool remote = typeChar is (byte)'r' or (byte)'R';
        if (!remote && typeChar is not ((byte)'d' or (byte)'D'))
        {
            return false;
        }

        if (!TryParseTimestamp(line[tokens[0]], out long timestampUs))
        {
            return false;
        }

        if (!TryParseId(line[tokens[2]], out uint id, out bool extended))
        {
            return false;
        }

        if (!Utf8Parser.TryParse(line[tokens[1]], out byte channel, out int _))
        {
            return false;
        }

        if (!Utf8Parser.TryParse(line[tokens[5]], out byte dlc, out int _) || dlc > 64)
        {
            return false;
        }

        var direction = line[tokens[3]];
        if (direction.Length == 0)
        {
            return false;
        }

        bool tx = direction[0] is (byte)'T' or (byte)'t';
        if (!tx && direction[0] is not ((byte)'R' or (byte)'r'))
        {
            return false;
        }

        var flags = CanFrameFlags.None;
        if (extended)
        {
            flags |= CanFrameFlags.Extended;
        }
        if (tx)
        {
            flags |= CanFrameFlags.Tx;
        }
        if (remote)
        {
            flags |= CanFrameFlags.Remote;
        }
        if (dlc > 8)
        {
            flags |= CanFrameFlags.Fd;
        }

        frame = new FrameLineData
        {
            TimestampUs = timestampUs,
            Id = id,
            Dlc = dlc,
            Channel = channel,
            Flags = flags,
            DataTokenIndex = 6,
            DataTokenCount = remote ? 0 : Math.Min(dlc, tokenCount - 6),
        };
        return true;
    }

    /// <summary>
    /// 解析 Vector CANoe 12.x 的 CAN FD 行：
    /// <c>time CANFD ch dir id [symbolicName] brs esi dlcCode byteCount data... decoded...</c>
    /// 只取 byteCount 个数据 token，后面的信号解码列直接忽略。
    /// </summary>
    private static bool TryParseCanFd(ReadOnlySpan<byte> line, Span<Range> tokens, int tokenCount, out FrameLineData frame)
    {
        frame = default;

        if (!TryParseTimestamp(line[tokens[0]], out long timestampUs))
        {
            return false;
        }

        if (!Utf8Parser.TryParse(line[tokens[2]], out byte channel, out int _))
        {
            return false;
        }

        var direction = line[tokens[3]];
        if (direction.Length == 0)
        {
            return false;
        }

        bool tx = direction[0] is (byte)'T' or (byte)'t';
        if (!tx && direction[0] is not ((byte)'R' or (byte)'r'))
        {
            return false;
        }

        if (!TryParseId(line[tokens[4]], out uint id, out bool extended))
        {
            return false;
        }

        // 在 ID 之后寻找 <brs> <esi> <dlcCode> <byteCount> 这四个字段。
        // 某些导出器会在 ID 后插入符号名（可能占多个 token），所以向后扫描有限窗口，
        // 用 DLC 编码表交叉校验 byteCount，避免把符号名误判成数据。
        int maxJ = Math.Min(12, tokenCount - 5);
        for (int j = 5; j <= maxJ; j++)
        {
            if (j + 4 > tokenCount)
            {
                break;
            }

            if (!TryParseSmallNumber(line[tokens[j]], 1, out _))
            {
                continue;
            }
            if (!TryParseSmallNumber(line[tokens[j + 1]], 1, out _))
            {
                continue;
            }
            if (!TryParseHexNibble(line[tokens[j + 2]], out int dlcCode) || dlcCode > 15)
            {
                continue;
            }
            if (!TryParseSmallNumber(line[tokens[j + 3]], 64, out int length))
            {
                continue;
            }
            if (length != CanFdLength(dlcCode) || j + 4 + length > tokenCount)
            {
                continue;
            }

            bool valid = true;
            for (int k = 0; k < length; k++)
            {
                if (!TryParseHexByte(line[tokens[j + 4 + k]], out _))
                {
                    valid = false;
                    break;
                }
            }
            if (!valid)
            {
                continue;
            }

            var flags = CanFrameFlags.Fd;
            if (extended)
            {
                flags |= CanFrameFlags.Extended;
            }
            if (tx)
            {
                flags |= CanFrameFlags.Tx;
            }

            frame = new FrameLineData
            {
                TimestampUs = timestampUs,
                Id = id,
                Dlc = (byte)length,
                Channel = channel,
                Flags = flags,
                DataTokenIndex = j + 4,
                DataTokenCount = length,
            };
            return true;
        }

        return false;
    }

    /// <summary>
    /// CAN FD 的 4 位 DLC 编码到实际字节数的映射：
    /// 0–8 直接对应，9–15 分别映射到 12/16/20/24/32/48/64。
    /// </summary>
    internal static int CanFdLength(int dlcCode) => dlcCode switch
    {
        <= 8 => dlcCode,
        9 => 12,
        10 => 16,
        11 => 20,
        12 => 24,
        13 => 32,
        14 => 48,
        15 => 64,
        _ => -1,
    };

    private static bool TokenEquals(ReadOnlySpan<byte> token, string upperAscii)
    {
        if (token.Length != upperAscii.Length)
        {
            return false;
        }
        for (int i = 0; i < token.Length; i++)
        {
            byte value = token[i];
            if (value is >= (byte)'a' and <= (byte)'z')
            {
                value -= 32;
            }
            if (value != upperAscii[i])
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryParseSmallNumber(ReadOnlySpan<byte> token, int max, out int value)
    {
        value = 0;
        if (token.IsEmpty)
        {
            return false;
        }
        int v = 0;
        foreach (byte c in token)
        {
            if (c < (byte)'0' || c > (byte)'9')
            {
                return false;
            }
            v = v * 10 + (c - (byte)'0');
            if (v > max)
            {
                return false;
            }
        }
        value = v;
        return true;
    }

    private static bool TryParseHexNibble(ReadOnlySpan<byte> token, out int value)
    {
        value = 0;
        if (token.IsEmpty || token.Length > 2)
        {
            return false;
        }
        int v = 0;
        foreach (byte c in token)
        {
            int digit = AschFormat.HexValue(c);
            if (digit < 0)
            {
                return false;
            }
            v = (v << 4) | digit;
        }
        value = v;
        return true;
    }

    public static bool TryParseTimestamp(ReadOnlySpan<byte> text, out long micros)
    {
        micros = 0;
        int i = 0;
        bool negative = false;
        if (i < text.Length && (text[i] == (byte)'-' || text[i] == (byte)'+'))
        {
            negative = text[i] == (byte)'-';
            i++;
        }

        long whole = 0;
        int wholeDigits = 0;
        while (i < text.Length && text[i] >= (byte)'0' && text[i] <= (byte)'9')
        {
            if (wholeDigits == 12)
            {
                return false;
            }
            whole = whole * 10 + (text[i] - (byte)'0');
            wholeDigits++;
            i++;
        }

        if (wholeDigits == 0 || i >= text.Length || text[i] != (byte)'.')
        {
            return false;
        }
        i++;

        int fraction = 0;
        int fractionDigits = 0;
        while (i < text.Length && text[i] >= (byte)'0' && text[i] <= (byte)'9')
        {
            if (fractionDigits < 6)
            {
                fraction = fraction * 10 + (text[i] - (byte)'0');
                fractionDigits++;
            }
            i++;
        }

        if (i != text.Length || fractionDigits == 0)
        {
            return false;
        }

        while (fractionDigits < 6)
        {
            fraction *= 10;
            fractionDigits++;
        }

        long value = whole * 1_000_000 + fraction;
        micros = negative ? -value : value;
        return true;
    }

    public static bool TryParseId(ReadOnlySpan<byte> text, out uint id, out bool extended)
    {
        id = 0;
        extended = false;
        int length = text.Length;
        if (length > 0 && (text[length - 1] == (byte)'x' || text[length - 1] == (byte)'X'))
        {
            extended = true;
            length--;
        }

        if (length is 0 or > 8)
        {
            return false;
        }

        uint value = 0;
        for (int i = 0; i < length; i++)
        {
            int digit = AschFormat.HexValue(text[i]);
            if (digit < 0)
            {
                return false;
            }
            value = (value << 4) | (uint)digit;
        }

        id = value;
        return true;
    }

    public static bool TryParseHexByte(ReadOnlySpan<byte> text, out byte value)
    {
        value = 0;
        if (text.Length is 0 or > 2)
        {
            return false;
        }

        int v = 0;
        for (int i = 0; i < text.Length; i++)
        {
            int digit = AschFormat.HexValue(text[i]);
            if (digit < 0)
            {
                return false;
            }
            v = (v << 4) | digit;
        }

        value = (byte)v;
        return true;
    }

    /// <summary>从一整行中抽取 payload，供 LazyFile 模式按需解码。</summary>
    /// <remarks>
    /// 经典 ASC 的数据从 token 6 开始；CAN FD 方言的数据位置由 FrameLineData 记录，
    /// 因此这里统一使用 DataTokenIndex/DataTokenCount，而不写死下标。
    /// </remarks>
    public static int ExtractPayload(ReadOnlySpan<byte> line, Span<Range> tokens, Span<byte> destination)
    {
        if (!TryParse(line, tokens, out var frame, out int tokenCount))
        {
            return 0;
        }
        return ExtractPayload(line, tokens, tokenCount, frame, destination);
    }

    public static int ExtractPayload(
        ReadOnlySpan<byte> line,
        Span<Range> tokens,
        int tokenCount,
        in FrameLineData frame,
        Span<byte> destination)
    {
        if ((frame.Flags & CanFrameFlags.Remote) != 0)
        {
            return 0;
        }

        int available = Math.Min(frame.Dlc, frame.DataTokenCount);
        int length = Math.Min(available, destination.Length);
        int written = 0;
        for (int i = 0; i < length; i++)
        {
            if (!TryParseHexByte(line[tokens[frame.DataTokenIndex + i]], out byte value))
            {
                break;
            }
            destination[i] = value;
            written++;
        }
        return written;
    }
}

/// <summary>按行读取字节流，返回的 Span 在下一次调用前有效。</summary>
internal sealed class LineReader
{
    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private int _pos;
    private int _end;
    private long _consumed;

    public LineReader(Stream stream, int bufferSize)
    {
        _stream = stream;
        _buffer = new byte[bufferSize];
    }

    /// <summary>当前已消费到的绝对字节位置。</summary>
    public long Position => _consumed + _pos;

    public bool TryReadLine(out ReadOnlySpan<byte> line, out long lineOffset)
    {
        while (true)
        {
            // 先在已缓冲的数据里找换行；找到就直接返回（去掉行尾 \r）。
            if (_end > _pos)
            {
                int index = Array.IndexOf(_buffer, (byte)'\n', _pos, _end - _pos);
                if (index >= 0)
                {
                    int start = _pos;
                    int length = index - start;
                    lineOffset = _consumed + start;
                    _pos = index + 1;
                    if (length > 0 && _buffer[start + length - 1] == (byte)'\r')
                    {
                        length--;
                    }
                    line = new ReadOnlySpan<byte>(_buffer, start, length);
                    return true;
                }
            }

            // 剩余数据里没有换行：把尾部搬到缓冲区开头，再补充新数据。
            // 这样跨块的行也能完整解析，且不需要拼接字符串。
            if (_pos > 0)
            {
                int remaining = _end - _pos;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_buffer, _pos, _buffer, 0, remaining);
                }
                _consumed += _pos;
                _end = remaining;
                _pos = 0;
            }

            if (_end == _buffer.Length)
            {
                // 超长行（正常 ASC 不会出现）：整块返回，交给解析器丢弃
                lineOffset = _consumed;
                line = new ReadOnlySpan<byte>(_buffer, 0, _end);
                _pos = _end;
                return true;
            }

            int read = _stream.Read(_buffer, _end, _buffer.Length - _end);
            if (read == 0)
            {
                // EOF：文件末尾可能没有换行，最后一段仍作为一行返回。
                if (_end > 0)
                {
                    lineOffset = _consumed;
                    line = new ReadOnlySpan<byte>(_buffer, 0, _end);
                    _pos = _end;
                    return true;
                }

                line = default;
                lineOffset = -1;
                return false;
            }
            _end += read;
        }
    }
}
