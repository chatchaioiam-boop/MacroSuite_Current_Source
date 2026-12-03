using System.Runtime.InteropServices;
using OpenCvSharp;

namespace DMO.VisualMacro.Services;

public static class BackgroundCapture
{
    private const uint PW_RENDERFULLCONTENT=0x2, DIB_RGB_COLORS=0;
    private const uint BI_RGB=0;
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth,biHeight; public ushort biPlanes,biBitCount;
        public uint biCompression,biSizeImage; public int biXPelsPerMeter,biYPelsPerMeter;
        public uint biClrUsed,biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors0, bmiColors1, bmiColors2; }

    [DllImport("user32.dll",SetLastError=true)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool GetWindowRect(nint hwnd,out RECT rect);
    [DllImport("user32.dll",SetLastError=true)] private static extern nint GetWindowDC(nint hwnd);
    [DllImport("user32.dll",SetLastError=true)] private static extern int ReleaseDC(nint hwnd,nint dc);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool PrintWindow(nint hwnd,nint hdc,uint flags);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern nint CreateCompatibleBitmap(nint hdc,int width,int height);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern nint SelectObject(nint hdc,nint obj);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern int GetDIBits(nint hdc,nint bitmap,uint start,uint lines,byte[] bits,ref BITMAPINFO info,uint usage);

    public static Mat Capture(nint hwnd)
    {
        if(hwnd==0 || !IsWindow(hwnd)) throw new InvalidOperationException("HWND ไม่ถูกต้อง");
        if(!GetWindowRect(hwnd,out var rect)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        int width=rect.Right-rect.Left,height=rect.Bottom-rect.Top;
        if(width<32 || height<32) throw new InvalidOperationException("ขนาดหน้าต่างเกมเล็กเกินไป");
        nint wndDc=GetWindowDC(hwnd);
        if(wndDc==0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        nint memDc=0,bitmap=0,old=0;
        try
        {
            memDc=CreateCompatibleDC(wndDc);
            if(memDc==0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            bitmap=CreateCompatibleBitmap(wndDc,width,height);
            if(bitmap==0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            old=SelectObject(memDc,bitmap);
            if(old==0 || old.ToInt64()==-1)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "SelectObject failed");
            if(!PrintWindow(hwnd,memDc,PW_RENDERFULLCONTENT))
                throw new InvalidOperationException("PrintWindow returned FALSE");
            var info=new BITMAPINFO { bmiHeader=new BITMAPINFOHEADER {
                biSize=(uint)Marshal.SizeOf<BITMAPINFOHEADER>(),biWidth=width,biHeight=-height,
                biPlanes=1,biBitCount=32,biCompression=BI_RGB,biSizeImage=(uint)(width*height*4)
            }};
            byte[] pixels=new byte[checked(width*height*4)];
            if(old!=0) { SelectObject(memDc,old); old=0; }
            int lines=GetDIBits(memDc,bitmap,0,(uint)height,pixels,ref info,DIB_RGB_COLORS);
            if(lines!=height) throw new InvalidOperationException($"GetDIBits returned {lines}/{height} scan lines");
            using var bgra=Mat.FromPixelData(height,width,MatType.CV_8UC4,pixels);
            var bgr=new Mat();
            Cv2.CvtColor(bgra,bgr,ColorConversionCodes.BGRA2BGR);
            return bgr;
        }
        finally
        {
            if(old!=0 && memDc!=0) SelectObject(memDc,old);
            if(bitmap!=0) DeleteObject(bitmap);
            if(memDc!=0) DeleteDC(memDc);
            ReleaseDC(hwnd,wndDc);
        }
    }
}