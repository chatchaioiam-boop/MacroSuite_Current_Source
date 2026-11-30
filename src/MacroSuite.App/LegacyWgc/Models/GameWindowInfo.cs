namespace DMO.VisualMacro.Models;

public sealed record GameWindowInfo(
    nint Handle, string Title, string ClassName, int ProcessId, string Executable, int Width, int Height)
{
    public string Display => $"{Title} | {Executable} | PID {ProcessId} | 0x{Handle.ToInt64():X}";
}
