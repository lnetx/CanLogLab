using System.Globalization;

namespace CanLogLab.Core;

/// <summary>
/// 对照组：最朴素的实现——每帧一个带字符串的 POCO（并实现 INotifyPropertyChanged）。
/// 只用于和列式方案做内存/速度对比，不建议在生产中使用。
/// </summary>
public sealed class NaiveCanFrame : System.ComponentModel.INotifyPropertyChanged
{
    public long TimestampUs { get; init; }
    public string Timestamp { get; init; } = string.Empty;
    public string Time => Timestamp;
    public string Channel { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string Direction { get; init; } = string.Empty;
    public string Dlc { get; init; } = string.Empty;
    public string Data { get; init; } = string.Empty;

    /// <summary>对照用：朴素方案不做高亮。</summary>
    public bool IsHighlighted => false;

#pragma warning disable CS0067 // 保留事件以模拟真实项目里的 INotifyPropertyChanged 实现
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
#pragma warning restore CS0067

    public override string ToString() =>
        $"{Timestamp} {Channel} {Id} {Direction} {Dlc} {Data}";
}

public static class NaiveLogLoader
{
    public static List<NaiveCanFrame> Load(string filePath, int maxFrames = int.MaxValue)
    {
        var frames = new List<NaiveCanFrame>();
        foreach (var line in File.ReadLines(filePath))
        {
            // 超长的系统变量行不可能是帧，直接跳过，避免 Split 产生大量临时字符串
            if (line.Length > 2048)
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 10 && parts[1].Equals("CANFD", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseCanFd(parts, out var canFdFrame))
                {
                    frames.Add(canFdFrame);
                    if (frames.Count >= maxFrames)
                    {
                        break;
                    }
                }
                continue;
            }

            if (parts.Length < 6)
            {
                continue;
            }

            string type = parts[4];
            if (type.Length != 1 || (type[0] != 'd' && type[0] != 'D' && type[0] != 'r' && type[0] != 'R'))
            {
                continue;
            }

            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            {
                continue;
            }

            string idToken = parts[2];
            bool extended = idToken.EndsWith('x') || idToken.EndsWith('X');
            if (extended)
            {
                idToken = idToken[..^1];
            }
            if (!uint.TryParse(idToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            int dlc = int.TryParse(parts[5], out int d) ? d : 0;
            bool remote = type[0] is 'r' or 'R';
            int dataCount = remote ? 0 : Math.Min(dlc, parts.Length - 6);
            string data = dataCount > 0
                ? string.Join(' ', parts.Skip(6).Take(dataCount)).ToUpperInvariant()
                : string.Empty;

            frames.Add(new NaiveCanFrame
            {
                TimestampUs = (long)Math.Round(seconds * 1_000_000d),
                Timestamp = parts[0],
                Channel = parts[1],
                Id = parts[2],
                Direction = parts[3],
                Dlc = parts[5],
                Data = data,
            });

            if (frames.Count >= maxFrames)
            {
                break;
            }
        }
        return frames;
    }

    private static bool TryParseCanFd(string[] parts, out NaiveCanFrame frame)
    {
        frame = null!;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            return false;
        }

        string direction = parts[3];
        if (direction.Length == 0 ||
            (direction[0] != 'R' && direction[0] != 'r' && direction[0] != 'T' && direction[0] != 't'))
        {
            return false;
        }

        string idToken = parts[4];
        string idBare = idToken.TrimEnd('x', 'X');
        if (!uint.TryParse(idBare, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        int maxJ = Math.Min(12, parts.Length - 5);
        for (int j = 5; j <= maxJ; j++)
        {
            if (j + 4 > parts.Length)
            {
                break;
            }
            if (!TrySmall(parts[j], 1, out _) || !TrySmall(parts[j + 1], 1, out _))
            {
                continue;
            }
            if (!TryHex(parts[j + 2], 15, out int dlcCode))
            {
                continue;
            }
            if (!TrySmall(parts[j + 3], 64, out int length) || length != LineParser.CanFdLength(dlcCode))
            {
                continue;
            }
            if (j + 4 + length > parts.Length)
            {
                continue;
            }

            bool valid = true;
            for (int k = 0; k < length; k++)
            {
                if (!TryHex(parts[j + 4 + k], 255, out _))
                {
                    valid = false;
                    break;
                }
            }
            if (!valid)
            {
                continue;
            }

            string data = length > 0
                ? string.Join(' ', parts.Skip(j + 4).Take(length)).ToUpperInvariant()
                : string.Empty;

            frame = new NaiveCanFrame
            {
                TimestampUs = (long)Math.Round(seconds * 1_000_000d),
                Timestamp = parts[0],
                Channel = parts[2],
                Id = idToken,
                Direction = direction,
                Dlc = length.ToString(CultureInfo.InvariantCulture),
                Data = data,
            };
            return true;
        }

        return false;
    }

    private static bool TrySmall(string text, int max, out int value)
    {
        value = 0;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed > max)
        {
            return false;
        }
        value = parsed;
        return true;
    }

    private static bool TryHex(string text, int max, out int value)
    {
        value = 0;
        if (!int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int parsed) || parsed > max)
        {
            return false;
        }
        value = parsed;
        return true;
    }
}
