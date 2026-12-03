using System.Collections.Generic;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MacroSuite.App.Services;

public sealed class HotkeyManager : IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint h, int id);

    const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_NOREPEAT = 0x4000;
    const int WM_HOTKEY = 0x0312;

    readonly HwndSource _src;
    readonly Dictionary<int, Action> _map = new();

    public HotkeyManager(Window w)
    {
        _src = (HwndSource)PresentationSource.FromVisual(w)!;
        _src.AddHook(WndProc);
    }

    public bool Register(int id, uint vk, bool ctrl, bool alt, bool shift, Action action)
    {
        uint m = MOD_NOREPEAT;
        if (ctrl) m |= MOD_CONTROL;
        if (alt) m |= MOD_ALT;
        if (shift) m |= MOD_SHIFT;
        if (!RegisterHotKey(_src.Handle, id, m, vk)) return false;
        _map[id] = action;
        return true;
    }

    nint WndProc(nint h, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == WM_HOTKEY && _map.TryGetValue((int)w, out var a))
        { try { a(); } catch { } }
        return nint.Zero;
    }

    public void Dispose()
    {
        foreach (var id in _map.Keys) UnregisterHotKey(_src.Handle, id);
        _map.Clear();
        _src.RemoveHook(WndProc);
    }
}