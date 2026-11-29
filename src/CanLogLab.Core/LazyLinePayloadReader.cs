using Microsoft.Win32.SafeHandles;

namespace CanLogLab.Core;

/// <summary>
/// LazyFile 模式的 payload 读取器：只保存每行在文件中的偏移，
/// 真正需要显示某一行时用 RandomAccess.Read 从原文件读一小段并解析。
/// 进程内存里没有任何 payload 副本。
/// </summary>
/// <remarks>
/// RandomAccess.Read 是按位置读取，不移动共享的文件指针，因此可被多个线程并发调用。
/// FileShare.ReadWrite 允许日志写入端仍在追加时打开（读到哪算哪）。
/// </remarks>
internal sealed class LazyLinePayloadReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly SafeFileHandle _handle;
    private readonly long _fileLength;

    public LazyLinePayloadReader(string filePath, ChunkedArray<long> lineOffsets)
    {
        // bufferSize 设为 1：走 RandomAccess 时 FileStream 自身的缓冲没有意义，避免双重缓存。
        _stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 1,
            FileOptions.RandomAccess);
        _handle = _stream.SafeFileHandle;
        _fileLength = _stream.Length;
        LineOffsets = lineOffsets;
    }

    public ChunkedArray<long> LineOffsets { get; }

    /// <summary>读取并解析某一行，返回写入 destination 的 payload 字节数。</summary>
    public int ReadPayload(int row, Span<byte> destination)
    {
        long offset = LineOffsets[row];
        if (offset < 0 || offset >= _fileLength)
        {
            return 0;
        }

        // 一行 ASC 通常 < 300 字节；1 KB 足够覆盖 64 字节 CAN FD + 解码列。
        Span<byte> buffer = stackalloc byte[1024];
        int available = (int)Math.Min(buffer.Length, _fileLength - offset);
        int read = RandomAccess.Read(_handle, buffer[..available], offset);
        if (read <= 0)
        {
            return 0;
        }

        var line = buffer[..read];
        int newline = line.IndexOf((byte)'\n');
        if (newline >= 0)
        {
            line = line[..newline];
        }
        if (line.Length > 0 && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        Span<Range> tokens = stackalloc Range[160];
        return LineParser.ExtractPayload(line, tokens, destination);
    }

    public void Dispose() => _stream.Dispose();
}
