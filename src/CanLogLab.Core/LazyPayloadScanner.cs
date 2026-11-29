namespace CanLogLab.Core;

/// <summary>
/// LazyFile 模式的 payload 搜索：不做逐行随机读，而是顺序扫描一遍文件。
/// 对 3GB 日志来说这是几十秒内可完成的 I/O，而逐行 RandomAccess 会是分钟级。
/// </summary>
internal static class LazyPayloadScanner
{
    /// <summary>
    /// 顺序扫描文件，返回 payload 命中且满足其他标量条件的原始行号。
    /// </summary>
    /// <remarks>
    /// 行号通过“成功解析的帧序号”递增得到，和构建索引时的行号规则一致——
    /// 被跳过的文件头/系统变量行不会让两边错位。
    /// 先做标量条件再抽取 payload，避免为不可能命中的行做无用解析。
    /// </remarks>
    public static int[] Search(CanLogIndex index, FrameQuery query, ReadOnlySpan<byte> pattern, CancellationToken cancellationToken)
    {
        var acc = new Acc(index.Count);
        Span<Range> tokens = stackalloc Range[160];
        Span<byte> data = stackalloc byte[64];

        using var stream = new FileStream(
            index.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            1 << 20,
            FileOptions.SequentialScan);
        var reader = new LineReader(stream, 1 << 20);

        int row = 0;
        while (reader.TryReadLine(out var line, out _))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!LineParser.TryParse(line, tokens, out var frame, out int tokenCount))
            {
                continue;
            }

            if (row >= index.Count)
            {
                break;
            }

            if (query.MatchesScalar(index, row))
            {
                int length = LineParser.ExtractPayload(line, tokens, tokenCount, frame, data);
                if (data[..length].IndexOf(pattern) >= 0)
                {
                    acc.Add(row);
                }
            }
            row++;
        }

        return acc.ToArray();
    }

    private sealed class Acc
    {
        private int[] _buffer;
        private int _count;

        public Acc(int expectedTotal)
        {
            _buffer = new int[Math.Clamp(expectedTotal / 16, 16, 1 << 20)];
        }

        public void Add(int row)
        {
            if (_count == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }
            _buffer[_count++] = row;
        }

        public int[] ToArray()
        {
            if (_count == 0)
            {
                return Array.Empty<int>();
            }
            if (_count != _buffer.Length)
            {
                Array.Resize(ref _buffer, _count);
            }
            return _buffer;
        }
    }
}
