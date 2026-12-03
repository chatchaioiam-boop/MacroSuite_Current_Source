using System.Runtime.InteropServices;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.Capture.Gdi;

public sealed class GdiBitBltProvider : ICaptureProvider
{
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BITMAPINFO bi, uint usage, out nint bits, nint sec, uint off);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);

    const uint SRCCOPY = 0x00CC0020;
    const uint PW_RENDERFULLCONTENT = 0x00000002;
    const long MaxFrameBytes = 256L * 1024 * 1024;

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
    int _consecutiveFailures;
    volatile bool _running;

    public Task StartAsync(CaptureRequest request, ICaptureSink sink, CancellationToken ct)
    {
        if (_running) throw new InvalidOperationException("GDI provider is already running");
        if (!IsWindow(request.Hwnd)) throw new ArgumentException("HWND ไม่ถูกต้อง", nameof(request));
        ArgumentNullException.ThrowIfNull(sink);
        ct.ThrowIfCancellationRequested();

        if (!GetClientRect(request.Hwnd, out var rc))
            throw new InvalidOperationException("GetClientRect ล้มเหลว");
        _w = checked(rc.R - rc.L);
        _h = checked(rc.B - rc.T);
        if (_w <= 0 || _h <= 0 || (long)_w * _h * 4 > MaxFrameBytes)
            throw new InvalidOperationException($"ขนาดหน้าต่างไม่เหมาะกับ GDI capture: {_w}x{_h}");

        _hwnd = request.Hwnd;
        _sink = sink;
        _consecutiveFailures = 0;

        nint screen = GetDC(0);
        if (screen == 0) throw new InvalidOperationException("GetDC(screen) ล้มเหลว");
        try { _memDc = CreateCompatibleDC(screen); }
        finally { ReleaseDC(0, screen); }
        if (_memDc == 0) throw new InvalidOperationException("CreateCompatibleDC ล้มเหลว");

        var bi = new BITMAPINFO
        {
            h = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _w, biHeight = -_h, biPlanes = 1, biBitCount = 32, biCompression = 0
            }
        };

        _dib = CreateDIBSection(_memDc, ref bi, 0, out _bits, 0, 0);
        if (_dib == 0 || _bits == 0)
        {
            ReleaseResources();
            throw new InvalidOperationException("CreateDIBSection ล้มเหลว");
        }

        _old = SelectObject(_memDc, _dib);
        if (_old == 0 || _old == new IntPtr(-1))
        {
            ReleaseResources();
            throw new InvalidOperationException("SelectObject ล้มเหลว");
        }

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
                long started = Environment.TickCount64;
                bool captured = false;
                nint source = GetDC(_hwnd);
                if (source != 0)
                {
                    try { captured = BitBlt(_memDc, 0, 0, _w, _h, source, 0, 0, SRCCOPY); }
                    finally { ReleaseDC(_hwnd, source); }
                }

                if (!captured)
                    captured = PrintWindow(_hwnd, _memDc, PW_RENDERFULLCONTENT);

                if (captured)
                {
                    _consecutiveFailures = 0;
                    NormalizeAlphaChannel();
                    var view = new FrameView(_bits, _w, _h, checked(_w * 4),
                        DateTime.UtcNow.Ticks, ++_id);
                    _sink?.OnFrame(in view);
                }
                else
                {
                    _consecutiveFailures++;
                    if (_consecutiveFailures == 1 || _consecutiveFailures % 30 == 0)
                        Faulted?.Invoke(this, new CaptureFault(Backend, "GDI_CAPTURE_FAILED",
                            $"BitBlt และ PrintWindow ล้มเหลวต่อเนื่อง {_consecutiveFailures} ครั้ง; ไม่ส่งเฟรมเก่าหรือ buffer ที่ไม่สมบูรณ์", true));
                }

                int remaining = delay - (int)(Environment.TickCount64 - started);
                if (remaining > 0) await Task.Delay(remaining, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _running = false;
            Faulted?.Invoke(this, new CaptureFault(Backend, "GDI_LOOP_FAILED", ex.Message, false));
        }
    }

    unsafe void NormalizeAlphaChannel()
    {
        // BI_RGB 32-bit DIBs expose BGRX; normalize the unused X byte so every
        // provider satisfies the shared BGRA32 frame contract.
        byte* pixels = (byte*)_bits;
        int length = checked(_w * _h * 4);
        for (int i = 3; i < length; i += 4)
            pixels[i] = 255;
    }

    public async Task StopAsync()
    {
        _running = false;
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop; }
            catch (OperationCanceledException) { }
        }
        ReleaseResources();
        _cts?.Dispose();
        _cts = null;
        _loop = null;
        _sink = null;
    }

    void ReleaseResources()
    {
        if (_memDc != 0 && _old != 0 && _old != new nint(-1))
            SelectObject(_memDc, _old);
        if (_dib != 0) DeleteObject(_dib);
        if (_memDc != 0) DeleteDC(_memDc);
        _memDc = _dib = _old = _bits = 0;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
