using System.Runtime.InteropServices;

namespace MacroSuite.InputTesting;

public enum DeliveryMode { SendInput, PostMessage }

public static class InputBuilder
{
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint extra; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint extra; }
    [StructLayout(LayoutKind.Sequential)] struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion U; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool PostMessage(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();

    const uint ME_MOVE = 0x0001, ME_LEFTDOWN = 0x0002, ME_LEFTUP = 0x0004,
               ME_RIGHTDOWN = 0x0008, ME_RIGHTUP = 0x0010,
               ME_MIDDLEDOWN = 0x0020, ME_MIDDLEUP = 0x0040,
               ME_WHEEL = 0x0800, ME_ABSOLUTE = 0x8000;
    const uint KE_EXTENDED = 0x0001, KE_KEYUP = 0x0002, KE_UNICODE = 0x0004;

    const uint WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_MOUSEMOVE = 0x0200,
               WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202,
               WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205,
               WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_MOUSEWHEEL = 0x020A;

    static readonly List<INPUT> Q = new(64);

    public static void MouseMoveAbs(int x, int y)
    {
        int sx = Math.Max(1, GetSystemMetrics(0)), sy = Math.Max(1, GetSystemMetrics(1));
        Q.Add(new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT {
            dx = (int)(x * 65535L / sx), dy = (int)(y * 65535L / sy),
            dwFlags = ME_MOVE | ME_ABSOLUTE } } });
    }

    public static void MouseButton(int button, bool down)
    {
        uint f = (button, down) switch
        {
            (0, true) => ME_LEFTDOWN, (0, false) => ME_LEFTUP,
            (1, true) => ME_RIGHTDOWN, (1, false) => ME_RIGHTUP,
            _ => down ? ME_MIDDLEDOWN : ME_MIDDLEUP
        };
        Q.Add(new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = f } } });
    }

    public static void Wheel(int delta) =>
        Q.Add(new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = ME_WHEEL, mouseData = (uint)delta } } });

    public static void Key(int vk, bool down, bool extended = false)
    {
        uint f = 0;
        if (!down) f |= KE_KEYUP;
        if (extended) f |= KE_EXTENDED;
        Q.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = (ushort)vk, dwFlags = f } } });
    }

    public static void Unicode(char c, bool down) =>
        Q.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KE_UNICODE | (down ? 0u : KE_KEYUP) } } });

    public static bool Flush(DeliveryMode mode, nint hwnd)
    {
        if (Q.Count == 0) return true;
        bool ok;
        if (mode == DeliveryMode.SendInput)
        {
            ok = SendInput((uint)Q.Count, Q.ToArray(), Marshal.SizeOf<INPUT>()) == Q.Count;
        }
        else
        {
            ok = true;
            foreach (var i in Q)
            {
                if (i.type == 0)
                {
                    int x = i.U.mi.dx, y = i.U.mi.dy;
                    if ((i.U.mi.dwFlags & ME_ABSOLUTE) != 0)
                    { x = x * Math.Max(1, GetSystemMetrics(0)) / 65535; y = y * Math.Max(1, GetSystemMetrics(1)) / 65535; }
                    nint lp = (y << 16) | (x & 0xFFFF);
                    uint m = (i.U.mi.dwFlags & ME_WHEEL) != 0 ? WM_MOUSEWHEEL
                        : (i.U.mi.dwFlags & ME_LEFTDOWN) != 0 ? WM_LBUTTONDOWN
                        : (i.U.mi.dwFlags & ME_LEFTUP) != 0 ? WM_LBUTTONUP
                        : (i.U.mi.dwFlags & ME_RIGHTDOWN) != 0 ? WM_RBUTTONDOWN
                        : (i.U.mi.dwFlags & ME_RIGHTUP) != 0 ? WM_RBUTTONUP
                        : (i.U.mi.dwFlags & ME_MIDDLEDOWN) != 0 ? WM_MBUTTONDOWN
                        : (i.U.mi.dwFlags & ME_MIDDLEUP) != 0 ? WM_MBUTTONUP : WM_MOUSEMOVE;
                    nint w = m == WM_MOUSEWHEEL ? (nint)(i.U.mi.mouseData << 16) : 0;
                    ok &= PostMessage(hwnd, m, w, lp);
                }
                else
                {
                    int vk = i.U.ki.wVk;
                    nint lp = 1 | (vk << 16);
                    if ((i.U.ki.dwFlags & KE_KEYUP) != 0) lp |= unchecked((nint)0xC0000000);
                    ok &= PostMessage(hwnd, (i.U.ki.dwFlags & KE_KEYUP) != 0 ? WM_KEYUP : WM_KEYDOWN, vk, lp);
                }
            }
        }
        Q.Clear();
        return ok;
    }

    public static void Abort() => Q.Clear();
    public static bool IsForeground(nint h) => GetForegroundWindow() == h;
    public static void MoveCursor(int x, int y) => SetCursorPos(x, y);
}