using System.Runtime.InteropServices;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.Capture.Gdi;

public sealed class GdiBitBltProvider : ICaptureProvider
{
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BITMAPINFO bi, uint usage, out nint bits, nint sec, uint off);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);

    const uint SRCCOPY = 0x00CC0020;
    const uint PW_RENDERFULLCONTENT = 0x2;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFO { public BITMAPINFOHEADER h; public uint c0, c1, c2; }

    public CaptureBackend Backend => CaptureBackend.GdiBitBlt;
    public CaptureCapabilities Capabilities => CaptureCapabilities.PerMonitorDpi;
    public bool IsRunning => _running;
    public event EventHandler<CaptureFault>? Faulted;

    nint _hwnd, _memDc, _dib, _old, _bits;
    int _w, _h;
    CancellationTokenSource? _cts;
    Task? _loop;
    ICaptureSink? _sink;
    ulong _id;
    bool _running;

    public Task StartAsync(CaptureRequest request, ICaptureSink sink, CancellationToken ct)
    {
        _hwnd = request.Hwnd; _sink = sink;
        GetClientRect(_hwnd, out var rc);
        _w = Math.Max(1, rc.R - rc.L); _h = Math.Max(1, rc.B - rc.T);

        nint screen = GetDC(0);
        _memDc = CreateCompatibleDC(screen);
        ReleaseDC(0, screen);

        var bi = new BITMAPINFO
        {
            h = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _w, biHeight = -_h, biPlanes = 1, biBitCount = 32, biCompression = 0
            }
        };
        _dib = CreateDIBSection(_memDc, ref bi, 0, out _bits, 0, 0);
        if (_dib == 0) throw new InvalidOperationException("CreateDIBSection failed");
        _old = SelectObject(_memDc, _dib);

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _running = true;
        _loop = Task.Run(() => LoopAsync(Math.Clamp(request.TargetFps, 1, 120), _cts.Token));
        return Task.CompletedTask;
    }

    async Task LoopAsync(int fps, CancellationToken ct)
    {
        int delay = Math.Max(1, 1000 / fps);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long t0 = Environment.TickCount64;
                nint src = GetDC(_hwnd);
                if (src != 0)
                {
                    if (!BitBlt(_memDc, 0, 0, _w, _h, src, 0, 0, SRCCOPY))
                    {
                        PrintWindow(_hwnd, _memDc, PW_RENDERFULLCONTENT);
                        Faulted?.Invoke(this, new CaptureFault(Backend, "GDI_BITBLT_FAIL",
                            "BitBlt ล้มเหลว ใช้ PrintWindow แทน", true));
                    }
                    ReleaseDC(_hwnd, src);
                }
                else PrintWindow(_hwnd, _memDc, PW_RENDERFULLCONTENT);

                var v = new FrameView(_bits, _w, _h, _w * 4, DateTime.UtcNow.Ticks, ++_id);
                _sink?.OnFrame(in v);

                int rest = delay - (int)(Environment.TickCount64 - t0);
                if (rest > 0) await Task.Delay(rest, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task StopAsync()
    {
        _running = false;
        _cts?.Cancel();
        if (_loop is not null) try { await _loop; } catch { }
        if (_old != 0) SelectObject(_memDc, _old);
        if (_dib != 0) DeleteObject(_dib);
        if (_memDc != 0) DeleteDC(_memDc);
        _memDc = _dib = _old = _bits = 0;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}