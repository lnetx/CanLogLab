using System.Globalization;
using System.Text;

namespace CanLogLab.Core;

/// <summary>
/// 生成合成 ASC 日志，用于压测和演示。输出格式与 Vector ASC 一致：
/// <c>   0.001000 1  18FEF100x       Rx   d 8 11 22 33 44 55 66 77 88</c>
/// </summary>
public static class SyntheticLogGenerator
{
    private const string Hex = "0123456789ABCDEF";

    private static readonly uint[] StandardIds =
    {
        0x0C9, 0x1A0, 0x2F1, 0x3B4, 0x4C0, 0x5E8, 0x6A2, 0x7DF,
    };

    private static readonly uint[] ExtendedIds =
    {
        0x18FEF100, 0x18FEF200, 0x18FF50E5, 0x18F00503, 0x19FF1234,
        0x0CF00400, 0x18EAFF00, 0x18DAF110, 0x18DAF120, 0x1CEBFF00,
    };

    /// <summary>每 <paramref name="markerPeriod"/> 帧插入一帧带标记 payload 的报文，方便演示过滤/高亮。</summary>
    public static readonly byte[] MarkerPayload = { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01, 0x02, 0x03 };

    public static void Generate(string filePath, int frameCount, int seed = 20261127, int markerPeriod = 50_000)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentOutOfRangeException.ThrowIfNegative(frameCount);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var writer = new StreamWriter(filePath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 1 << 20);
        writer.WriteLine("date Thu Nov 27 10:00:00.000 am 2026");
        writer.WriteLine("base hex  timestamps absolute");
        writer.WriteLine("internal events logged");
        writer.WriteLine("// version 9.0.0");
        writer.WriteLine("Begin Triggerblock Thu Nov 27 10:00:00.000 am 2026");
        writer.WriteLine("   0.000000 Start of measurement");

        var random = new Random(seed);
        long timestampUs = 0;
        Span<byte> data = stackalloc byte[8];

        for (int i = 0; i < frameCount; i++)
        {
            timestampUs += random.Next(20, 5_000);

            bool marker = markerPeriod > 0 && i > 0 && (i % markerPeriod) == 0;
            bool extended = marker || random.Next(4) != 0;
            uint id = marker ? 0x18DAF1F0u : (extended
                ? ExtendedIds[random.Next(ExtendedIds.Length)]
                : StandardIds[random.Next(StandardIds.Length)]);
            int channel = random.Next(1, 3);
            bool tx = random.Next(2) == 0;
            int dlc = marker ? 8 : random.Next(0, 9);

            if (marker)
            {
                MarkerPayload.CopyTo(data);
            }
            else
            {
                for (int b = 0; b < dlc; b++)
                {
                    data[b] = (byte)random.Next(256);
                }
            }

            writer.Write("   ");
            WriteTimestamp(writer, timestampUs);
            writer.Write(' ');
            writer.Write(channel);
            writer.Write("  ");
            WriteId(writer, id, extended);
            writer.Write(tx ? "  Tx   d " : "  Rx   d ");
            writer.Write(dlc);
            for (int b = 0; b < dlc; b++)
            {
                writer.Write(' ');
                WriteHexByte(writer, data[b]);
            }
            writer.Write('\n');
        }

        writer.WriteLine("End TriggerBlock");
    }

    private static void WriteTimestamp(TextWriter writer, long micros)
    {
        long seconds = micros / 1_000_000;
        int fraction = (int)(micros % 1_000_000);
        writer.Write(seconds.ToString(CultureInfo.InvariantCulture));
        writer.Write('.');

        Span<char> digits = stackalloc char[6];
        for (int i = 5; i >= 0; i--)
        {
            digits[i] = (char)('0' + fraction % 10);
            fraction /= 10;
        }
        writer.Write(digits);
    }

    private static void WriteId(TextWriter writer, uint id, bool extended)
    {
        Span<char> buffer = stackalloc char[8];
        int p = 8;
        do
        {
            buffer[--p] = Hex[(int)(id & 0xF)];
            id >>= 4;
        }
        while (id != 0 || p > 7);

        writer.Write(buffer[p..]);
        if (extended)
        {
            writer.Write('x');
        }
    }

    private static void WriteHexByte(TextWriter writer, byte value)
    {
        writer.Write(Hex[value >> 4]);
        writer.Write(Hex[value & 0xF]);
    }
}
