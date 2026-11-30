using System.Reflection;
using System.Runtime.InteropServices;
using MacroSuite.Capture.Abstractions;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace MacroSuite.Capture.Windows;

public sealed class WindowsCaptureProvider : ICaptureProvider
{
    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess { nint GetInterface(ref Guid iid); }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow([In] nint window, [In] ref Guid iid);
        nint CreateForMonitor([In] nint monitor, [In] ref Guid iid);
    }

    [DllImport("combase.dll")] static extern int RoGetActivationFactory(nint hstring, ref Guid iid, out nint factory);
    [DllImport("combase.dll")] static extern int WindowsCreateString(string src, int len, out nint hstring);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(nint hstring);
    [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint d3d);

    static void Hr(int hr, string what)
    { if (hr < 0) throw new InvalidOperationException(what + " failed: HRESULT 0x" + hr.ToString("X8")); }

    ID3D11Device? _device;
    ID3D11DeviceContext? _ctx;
    ID3D11Texture2D? _staging;
    IDirect3DDevice? _rtDevice;
    GraphicsCaptureItem? _item;
    Direct3D11CaptureFramePool? _pool;
    GraphicsCaptureSession? _session;
    ICaptureSink? _sink;
    ulong _frameId;
    bool _running;
    readonly object _sync = new();

    public CaptureBackend Backend => CaptureBackend.WindowsGraphicsCapture;
    public CaptureCapabilities Capabilities =>
        CaptureCapabilities.OccludedWindow | CaptureCapabilities.HardwareCursor |
        CaptureCapabilities.PerMonitorDpi | CaptureCapabilities.NoBorderArtifact;
    public bool IsRunning => _running;
    public event EventHandler<CaptureFault>? Faulted;

    public Task StartAsync(CaptureRequest request, ICaptureSink sink, CancellationToken ct)
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            Raise("WGC_UNSUPPORTED", "Windows Graphics Capture not supported on this machine", false);
            throw new PlatformNotSupportedException("WGC unsupported");
        }

        _sink = sink;

        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
        var hr = D3D11.D3D11CreateDevice(null, DriverType.Hardware,
            DeviceCreationFlags.BgraSupport, levels, out _device, out _, out _ctx);
        if (hr.Failure) throw new InvalidOperationException("D3D11CreateDevice failed: " + hr.Description);

        using (var dxgi = _device!.QueryInterface<IDXGIDevice>())
        {
            Hr(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint abi), "CreateDirect3D11DeviceFromDXGIDevice");
            _rtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(abi);
            Marshal.Release(abi);
        }

        _item = CreateItem(request.Hwnd);
        _item.Closed += OnItemClosed;

        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _rtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, _item.Size);
        _pool.FrameArrived += OnFrameArrived;

        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = request.IncludeCursor;
        TrySetNoBorder(_session);
        _running = true;
        try { _session.StartCapture(); }
        catch { _running = false; throw; }
        return Task.CompletedTask;
    }

    void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_sync)
        {
            if (!_running) return;
            try
            {
                using var frame = sender.TryGetNextFrame();
                if (frame is null || _ctx is null || _device is null) return;

                using var surface = frame.Surface;
                var access = surface.As<IDirect3DDxgiInterfaceAccess>();
                var texIid = typeof(ID3D11Texture2D).GUID;
                nint texPtr = access.GetInterface(ref texIid);
                using var tex = new ID3D11Texture2D(texPtr);

                var desc = tex.Description;
                EnsureStaging(desc);

                _ctx.CopyResource(_staging!, tex);
                var map = _ctx.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var view = new FrameView(map.DataPointer, (int)desc.Width, (int)desc.Height,
                        (int)map.RowPitch, DateTime.UtcNow.Ticks, ++_frameId);
                    _sink?.OnFrame(in view);
                }
                finally { _ctx.Unmap(_staging!, 0); }
            }
            catch (Exception ex)
            {
                Raise("WGC_FRAME_CALLBACK_FAILED", ex.Message, true);
            }
        }
    }

    void EnsureStaging(Texture2DDescription d)
    {
        if (_staging is not null && _staging.Description.Width == d.Width && _staging.Description.Height == d.Height)
            return;
        _staging?.Dispose();
        _staging = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
        });
    }

    void OnItemClosed(GraphicsCaptureItem sender, object args) =>
        Raise("WGC_ITEM_CLOSED", "target window closed", false);

    // IsBorderRequired exists only from Windows 11 22000; TFM 19041 projection lacks it
    static readonly PropertyInfo? NoBorderProp =
        typeof(GraphicsCaptureSession).GetProperty("IsBorderRequired");

    static void TrySetNoBorder(GraphicsCaptureSession s)
    {
        if (NoBorderProp is null || !NoBorderProp.CanWrite) return;
        try { NoBorderProp.SetValue(s, false); } catch (Exception) { }
    }

    static GraphicsCaptureItem CreateItem(nint hwnd)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Hr(WindowsCreateString(cls, cls.Length, out nint hstr), "WindowsCreateString");
        var iid = typeof(IGraphicsCaptureItemInterop).GUID;
        try
        {
            Hr(RoGetActivationFactory(hstr, ref iid, out nint fac), "RoGetActivationFactory");
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(fac);
            var itemIid = typeof(GraphicsCaptureItem).GUID;
            nint itemPtr = interop.CreateForWindow(hwnd, ref itemIid);
            try { return GraphicsCaptureItem.FromAbi(itemPtr); }
            finally { Marshal.Release(itemPtr); Marshal.Release(fac); }
        }
        finally { WindowsDeleteString(hstr); }
    }

    void Raise(string code, string msg, bool rec) =>
        Faulted?.Invoke(this, new CaptureFault(Backend, code, msg, rec));

    public Task StopAsync()
    {
        lock (_sync)
        {
            _running = false;
            if (_pool is not null) _pool.FrameArrived -= OnFrameArrived;
            try { _session?.Dispose(); } catch { }
            try { _pool?.Dispose(); } catch { }
            if (_item is not null) _item.Closed -= OnItemClosed;
            _session = null; _pool = null; _item = null; _sink = null;
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _staging?.Dispose(); _ctx?.Dispose(); _device?.Dispose();
        _staging = null; _ctx = null; _device = null; _rtDevice = null;
    }
}