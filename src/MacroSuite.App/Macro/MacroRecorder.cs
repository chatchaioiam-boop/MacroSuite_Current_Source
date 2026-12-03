using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MacroSuite.App.Macro;

public sealed class MacroRecorder : IDisposable
{
    [DllImport("user32.dll")] static extern nint SetWindowsHookEx(int id, HookProc cb, nint mod, uint tid);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint h);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint h, int code, nint w, nint l);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("kernel32.dll")] static extern nint GetModuleHandle(string? name);

    delegate nint HookProc(int code, nint w, nint l);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public nint extra; }
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nint extra; }

    const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;

    readonly HookProc _kb, _ms;
    nint _hKb, _hMs;
    readonly Stopwatch _clock = new();
    int _lastX, _lastY;

    public MacroDocument Document { get; } = new();
    public bool IsRecording { get; private set; }
    public event EventHandler<MacroEvent>? EventRecorded;

    public MacroRecorder() { _kb = OnKeyboard; _ms = OnMouse; }

    public void Start()
    {
        Document.Events.Clear();
        _clock.Restart();
        GetCursorPos(out var p); _lastX = p.X; _lastY = p.Y;
        _hKb = SetWindowsHookEx(WH_KEYBOARD_LL, _kb, GetModuleHandle(null), 0);
        _hMs = SetWindowsHookEx(WH_MOUSE_LL, _ms, GetModuleHandle(null), 0);
        IsRecording = true;
    }

    nint OnKeyboard(int code, nint w, nint l)
    {
        if (code >= 0 && IsRecording)
        {
            var d = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
            bool down = w == 0x0100 || w == 0x0104;
            Add(new KeyEvent(_clock.ElapsedMilliseconds, (int)d.vkCode, down, (d.flags & 0x01) != 0));
        }
        return CallNextHookEx(_hKb, code, w, l);
    }

    nint OnMouse(int code, nint w, nint l)
    {
        if (code >= 0 && IsRecording)
        {
            var d = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
            long t = _clock.ElapsedMilliseconds;
            switch (w)
            {
                case 0x0200:
                    if (Math.Abs(d.pt.X - _lastX) > 1 || Math.Abs(d.pt.Y - _lastY) > 1)
                    { _lastX = d.pt.X; _lastY = d.pt.Y; Add(new MouseMoveEvent(t, d.pt.X, d.pt.Y)); }
                    break;
                case 0x0201: Add(new MouseButtonEvent(t, 0, true)); break;
                case 0x0202: Add(new MouseButtonEvent(t, 0, false)); break;
                case 0x0204: Add(new MouseButtonEvent(t, 1, true)); break;
                case 0x0205: Add(new MouseButtonEvent(t, 1, false)); break;
                case 0x0207: Add(new MouseButtonEvent(t, 2, true)); break;
                case 0x0208: Add(new MouseButtonEvent(t, 2, false)); break;
                case 0x020A: Add(new WheelEvent(t, (short)(d.mouseData >> 16))); break;
            }
        }
        return CallNextHookEx(_hMs, code, w, l);
    }

    void Add(MacroEvent e) { Document.Events.Add(e); EventRecorded?.Invoke(this, e); }

    public void Stop()
    {
        IsRecording = false;
        if (_hKb != 0) UnhookWindowsHookEx(_hKb);
        if (_hMs != 0) UnhookWindowsHookEx(_hMs);
        _hKb = _hMs = 0;
        _clock.Stop();
        Document.Events.Sort((a, b) => a.AtMs.CompareTo(b.AtMs));
    }

    public void Dispose() { if (IsRecording) Stop(); }
}