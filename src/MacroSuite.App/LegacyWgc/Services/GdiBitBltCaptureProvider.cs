using System.Runtime.InteropServices;
using OpenCvSharp;

namespace DMO.VisualMacro.Services;

/// <summary>Visible-desktop fallback. Occluded/minimized windows may produce incomplete pixels.</summary>
public sealed class GdiBitBltCaptureProvider : IWindowCaptureProvider
{
    private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000, DIB_RGB_COLORS = 0, BI_RGB = 0;
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors0, bmiColors1, bmiColors2; }

    [DllImport("user32.dll", SetLastError=true)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll", SetLastError=true)] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll", SetLastError=true)] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern bool BitBlt(nint dst, int x, int y, int width, int height, nint src, int srcX, int srcY, uint rop);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern bool DeleteDC(nint dc);

    public string Id => "gdi-bitblt";
    public string DisplayName => "GDI BitBlt (visible desktop)";

    public Mat Capture(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) throw new InvalidOperationException("HWND ไม่ถูกต้อง");
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetForegroundWindow() != hwnd)
            throw new InvalidOperationException("GDI BitBlt fallback ใช้ได้เฉพาะหน้าต่างที่มองเห็นและอยู่ foreground เท่านั้น");
        if (!GetWindowRect(hwnd, out var r)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        int width = r.Right-r.Left, height = r.Bottom-r.Top;
        if (width < 32 || height < 32) throw new InvalidOperationException("ขนาดหน้าต่างเล็กเกินไป");
        nint screen = GetDC(0);
        if (screen == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            bitmap = CreateCompatibleBitmap(screen, width, height);
            if (bitmap == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            previous = SelectObject(memory, bitmap);
            if (previous == 0 || previous.ToInt64() == -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            if (!BitBlt(memory, 0, 0, width, height, screen, r.Left, r.Top, SRCCOPY | CAPTUREBLT))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "BitBlt failed");
            SelectObject(memory, previous); previous = 0;
            var info = new BITMAPINFO { bmiHeader = new BITMAPINFOHEADER {
                biSize=(uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth=width, biHeight=-height,
                biPlanes=1, biBitCount=32, biCompression=BI_RGB, biSizeImage=(uint)checked(width*height*4)
            }};
            byte[] pixels = new byte[checked(width*height*4)];
            int lines = GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref info, DIB_RGB_COLORS);
            if (lines != height) throw new InvalidOperationException($"GetDIBits returned {lines}/{height} lines");
            using var bgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, pixels);
            var bgr = new Mat(); Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR); return bgr;
        }
        finally
        {
            if (previous != 0 && memory != 0) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }
}
