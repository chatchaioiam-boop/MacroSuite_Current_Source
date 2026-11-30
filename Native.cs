using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace DmoDiag;

internal static class Native
{
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_KEYUP = 0x0101;

    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    public static Rectangle Rect(IntPtr h)
    {
        if (!GetWindowRect(h, out RECT r)) return Rectangle.Empty;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    public static string Title(IntPtr h) { var sb = new StringBuilder(512); GetWindowTextW(h, sb, sb.Capacity); return sb.ToString(); }
    public static string Class(IntPtr h) { var sb = new StringBuilder(512); GetClassNameW(h, sb, sb.Capacity); return sb.ToString(); }

    public static bool IsExtended(int vk) => vk switch
    {
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 => true,
        0x2D or 0x2E or 0x90 or 0x6F or 0xA3 or 0xA5 or 0x5B or 0x5C => true,
        _ => false
    };

    public static IntPtr MakeKeyLParam(int vk, bool keyUp, bool extended)
    {
        uint sc = MapVirtualKeyW((uint)vk, 0) & 0xFF;
        uint lp = 1u | (sc << 16);
        if (extended) lp |= 1u << 24;
        if (keyUp) lp |= (1u << 30) | (1u << 31);
        return new IntPtr((long)lp);
    }

    public static string VkName(int vk) => vk switch
    {
        0x09 => "TAB", 0x31 => "1", 0x70 => "F1", 0x71 => "F2", 0x72 => "F3", 0x73 => "F4",
        0x20 => "SPACE", 0x0D => "ENTER", _ => "VK_0x" + vk.ToString("X2")
    };

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] p, int cb);

    public static bool SendKey(int vk, bool down)
    {
        var inp = new INPUT[1];
        inp[0].type = 1;
        inp[0].ki.wVk = (ushort)vk;
        inp[0].ki.wScan = (ushort)MapVirtualKeyW((uint)vk, 0);
        inp[0].ki.dwFlags = down ? 0u : 2u;
        if (Marshal.SizeOf<INPUT>() != 40) throw new InvalidOperationException("INPUT size != 40: " + Marshal.SizeOf<INPUT>());
        return SendInput(1, inp, Marshal.SizeOf<INPUT>()) == 1;
    }

    public static Bitmap PrintWindowBitmap(IntPtr hwnd, Rectangle r, uint flags)
    {
        if (r.Width <= 0 || r.Height <= 0) return null;
        IntPtr hdc = GetWindowDC(hwnd);
        if (hdc == IntPtr.Zero) return null;
        IntPtr mem = CreateCompatibleDC(hdc);
        IntPtr bmp = CreateCompatibleBitmap(hdc, r.Width, r.Height);
        IntPtr old = SelectObject(mem, bmp);
        try
        {
            if (!PrintWindow(hwnd, mem, flags)) return null;
            return ToBitmap(bmp, r.Width, r.Height);
        }
        finally
        {
            SelectObject(mem, old); DeleteObject(bmp); DeleteDC(mem); ReleaseDC(hwnd, hdc);
        }
    }

    public static Bitmap BitBltBitmap(IntPtr hwnd, Rectangle r)
    {
        if (r.Width <= 0 || r.Height <= 0) return null;
        IntPtr hdc = GetWindowDC(hwnd);
        if (hdc == IntPtr.Zero) return null;
        IntPtr mem = CreateCompatibleDC(hdc);
        IntPtr bmp = CreateCompatibleBitmap(hdc, r.Width, r.Height);
        IntPtr old = SelectObject(mem, bmp);
        try
        {
            if (!BitBlt(mem, 0, 0, r.Width, r.Height, hdc, 0, 0, 0x00CC0020)) return null;
            return ToBitmap(bmp, r.Width, r.Height);
        }
        finally
        {
            SelectObject(mem, old); DeleteObject(bmp); DeleteDC(mem); ReleaseDC(hwnd, hdc);
        }
    }

    static Bitmap ToBitmap(IntPtr hbmp, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        IntPtr dst = g.GetHdc();
        IntPtr mem = CreateCompatibleDC(dst);
        IntPtr old = SelectObject(mem, hbmp);
        BitBlt(dst, 0, 0, w, h, mem, 0, 0, 0x00CC0020);
        SelectObject(mem, old); DeleteDC(mem); g.ReleaseHdc(dst);
        return bmp;
    }
}