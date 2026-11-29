using System.Globalization;

namespace CanLogLab.Core;

/// <summary>显示层专用格式化：只在行被真正物化时才产生字符串。</summary>
public static class AschFormat
{
    private const string HexDigits = "0123456789ABCDEF";

    public static string FormatTimestamp(long micros)
    {
        bool negative = micros < 0;
        long absolute = negative ? -micros : micros;
        long seconds = absolute / 1_000_000;
        long frac = absolute % 1_000_000;
        string sign = negative ? "-" : string.Empty;
        return sign + seconds.ToString(CultureInfo.InvariantCulture) + "." + frac.ToString("D6", CultureInfo.InvariantCulture);
    }

    public static string FormatId(uint id, bool extended)
    {
        var text = id.ToString("X", CultureInfo.InvariantCulture);
        return extended ? text + "x" : text;
    }

    public static string FormatData(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        Span<char> chars = stackalloc char[data.Length * 3];
        int p = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (i > 0)
            {
                chars[p++] = ' ';
            }
            byte b = data[i];
            chars[p++] = HexDigits[b >> 4];
            chars[p++] = HexDigits[b & 0x0F];
        }
        return new string(chars[..p]);
    }

    public static int HexValue(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => -1,
    };
}
