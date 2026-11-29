namespace CanLogLab.Core;

[Flags]
public enum CanFrameFlags : byte
{
    None = 0,
    Extended = 1,
    Tx = 2,
    Remote = 4,
    Fd = 8,
    Error = 16,
}
