using System.Runtime.InteropServices;

namespace MacroSuite.App.Services;

public static class WindowPicker
{
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint h, char[] buf, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint h, char[] buf, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    public static nint PickUnderCursor()
    {
        GetCursorPos(out var p);
        return GetAncestor(WindowFromPoint(p), 2);
    }

    public static (string Title, string Class, int Pid) Describe(nint h)
    {
        var t = new char[256]; var c = new char[256];
        GetWindowText(h, t, 256); GetClassName(h, c, 256);
        GetWindowThreadProcessId(h, out uint pid);
        return (new string(t).TrimEnd('\0'), new string(c).TrimEnd('\0'), (int)pid);
    }
}