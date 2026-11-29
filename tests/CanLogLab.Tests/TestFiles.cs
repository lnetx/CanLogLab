using System.Text;

namespace CanLogLab.Tests;

internal sealed class TempAscFile : IDisposable
{
    public TempAscFile(string content)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "canloglab_" + Guid.NewGuid().ToString("N") + ".asc");
        File.WriteAllText(Path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public string Path { get; }

    public void Dispose()
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (File.Exists(Path))
                {
                    File.Delete(Path);
                }
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
        }
    }
}

internal static class SampleLog
{
    public const string Text =
        "date Thu Nov 27 10:00:00.000 am 2026\r\n" +
        "base hex  timestamps absolute\r\n" +
        "internal events logged\r\n" +
        "// version 9.0.0\r\n" +
        "Begin Triggerblock Thu Nov 27 10:00:00.000 am 2026\r\n" +
        "   0.000000 Start of measurement\r\n" +
        "   0.001000 1  18FEF100x       Rx   d 8 11 22 33 44 55 66 77 88\r\n" +
        "   0.002500 2  123             Tx   d 3 AA BB CC\r\n" +
        "   0.003000 1  7DF             Rx   r 0\r\n" +
        "   0.004000 2  18FF50E5x       Tx   d 8 DE AD BE EF 00 01 02 03\r\n" +
        "   0.005000 1  18FEF100x       Rx   d 2 99 88\r\n" +
        "End TriggerBlock\r\n";
}
