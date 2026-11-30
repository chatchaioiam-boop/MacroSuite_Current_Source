using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DMO.VisualMacro.Services;

public sealed class WindowsGraphicsCaptureProvider : IWindowCaptureProvider, IDisposable
{
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private readonly object _gate = new();
    private readonly AutoResetEvent _frameReady = new(false);

    private IDirect3DDevice? _device;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Mat? _latestFrame;

    private nint _hwnd;
    private int _poolWidth;
    private int _poolHeight;
    private long _frameVersion;
    private long _consumedVersion;
    private Exception? _lastError;
    private int _processing;
    private int _callbacksInFlight;
    private long _framesArrived;
    private long _framesProcessed;
    private long _framesDroppedBusy;
    private long _firstFrameTimestamp;
    private bool _disposed;

    public string Id => "windows-graphics-capture";
    public string DisplayName => "Windows Graphics Capture (D3D11)";

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
        nint CreateForMonitor(nint monitor, ref Guid iid);
    }

    private static readonly Guid CaptureItemIid =
        new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        nint adapter,
        int driverType,
        nint software,
        uint flags,
        nint featureLevels,
        uint featureLevelsCount,
        uint sdkVersion,
        out nint device,
        out uint featureLevel,
        out nint immediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        nint dxgiDevice,
        out nint graphicsDevice);

    private static IDirect3DDevice CreateD3DDevice()
    {
        nint device = 0;
        nint context = 0;
        nint dxgi = 0;
        nint graphicsDevice = 0;

        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(
                nint.Zero,
                1,
                nint.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                nint.Zero,
                0,
                D3D11_SDK_VERSION,
                out device,
                out _,
                out context));

            Guid dxgiIid = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(
                Marshal.QueryInterface(device, ref dxgiIid, out dxgi));

            Marshal.ThrowExceptionForHR(
                CreateDirect3D11DeviceFromDXGIDevice(dxgi, out graphicsDevice));

            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevice);
        }
        finally
        {
            if (graphicsDevice != 0) Marshal.Release(graphicsDevice);
            if (dxgi != 0) Marshal.Release(dxgi);
            if (context != 0) Marshal.Release(context);
            if (device != 0) Marshal.Release(device);
        }
    }

    private static GraphicsCaptureItem CreateItem(nint hwnd)
    {
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        Guid iid = CaptureItemIid;
        nint pointer = factory.CreateForWindow(hwnd, ref iid);

        if (pointer == 0)
            throw new InvalidOperationException("WGC returned a null GraphicsCaptureItem");

        try
        {
            return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(pointer);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    private void EnsureInitialized(nint hwnd)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_pool is not null)
            {
                if (_hwnd != hwnd)
                    throw new InvalidOperationException("WGC provider is already bound to another HWND");
                return;
            }

            if (hwnd == 0)
                throw new ArgumentException("Invalid HWND", nameof(hwnd));

            IDirect3DDevice? device = null;
            GraphicsCaptureItem? item = null;
            Direct3D11CaptureFramePool? pool = null;
            GraphicsCaptureSession? session = null;
            bool subscribed = false;

            try
            {
                device = CreateD3DDevice();
                item = CreateItem(hwnd);

                if (item.Size.Width <= 0 || item.Size.Height <= 0)
                    throw new InvalidOperationException("WGC target has invalid dimensions");

                pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    device,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    3,
                    item.Size);

                session = pool.CreateCaptureSession(item);

                _device = device;
                _item = item;
                _pool = pool;
                _session = session;
                _hwnd = hwnd;
                _poolWidth = item.Size.Width;
                _poolHeight = item.Size.Height;
                _frameVersion = 0;
                _consumedVersion = 0;
                _lastError = null;
                _framesArrived = 0;
                _framesProcessed = 0;
                _framesDroppedBusy = 0;
                _firstFrameTimestamp = 0;

                // Subscribe before StartCapture so the first frame cannot race past the handler.
                pool.FrameArrived += OnFrameArrived;
                subscribed = true;
                session.StartCapture();

                // Transfer ownership only after subscription and StartCapture succeed.
                device = null;
                item = null;
                pool = null;
                session = null;
            }
            catch
            {
                if (subscribed && pool is not null)
                {
                    try { pool.FrameArrived -= OnFrameArrived; } catch { }
                }

                _session = null;
                _pool = null;
                _item = null;
                _device = null;
                _hwnd = 0;
                _poolWidth = 0;
                _poolHeight = 0;
                _frameVersion = 0;
                _consumedVersion = 0;
                _lastError = null;

                try { session?.Dispose(); } catch { }
                try { pool?.Dispose(); } catch { }

                try { (device as IDisposable)?.Dispose(); } catch { }

                throw;
            }
        }
    }
    private async void OnFrameArrived(
        Direct3D11CaptureFramePool sender,
        object args)
    {
        Interlocked.Increment(ref _framesArrived);

        lock (_gate)
        {
            if (_disposed)
                return;

            _callbacksInFlight++;
        }

        try
        {
            if (Interlocked.Exchange(ref _processing, 1) != 0)
            {
                Interlocked.Increment(ref _framesDroppedBusy);

                // Drain the pending frame so the FramePool can continue delivering frames.
                using (var droppedFrame = sender.TryGetNextFrame())
                {
                }

                return;
            }

            try
            {
                bool resizeRequired = false;
                int frameWidth;
                int frameHeight;

                using (var frame = sender.TryGetNextFrame())
                {
                    if (frame is null)
                        return;

                    var contentSize = frame.ContentSize;
                    frameWidth = contentSize.Width;
                    frameHeight = contentSize.Height;

                    if (frameWidth <= 0 || frameHeight <= 0)
                        return;

                    lock (_gate)
                    {
                        if (_disposed)
                            return;

                        resizeRequired =
                            frameWidth != _poolWidth ||
                            frameHeight != _poolHeight;
                    }

                    if (!resizeRequired)
                    {
                        using var bitmap =
                            await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);

                        using var bgra = SoftwareBitmap.Convert(
                            bitmap,
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Ignore);

                        int width = bgra.PixelWidth;
                        int height = bgra.PixelHeight;
                        int byteCount = checked(width * height * 4);

                        var buffer = new Windows.Storage.Streams.Buffer((uint)byteCount)
                        {
                            Length = (uint)byteCount
                        };

                        bgra.CopyToBuffer(buffer);

                        byte[] pixels = new byte[byteCount];

                        using (var reader = DataReader.FromBuffer(buffer))
                            reader.ReadBytes(pixels);

                        using var mat = new Mat(height, width, MatType.CV_8UC4);

                        Marshal.Copy(pixels, 0, mat.Data, byteCount);

                        lock (_gate)
                        {
                            if (_disposed)
                                return;

                            _latestFrame?.Dispose();
                            _latestFrame = mat.Clone();

                            _frameVersion++;
                            Interlocked.Increment(ref _framesProcessed);
                            Interlocked.CompareExchange(
                                ref _firstFrameTimestamp,
                                Stopwatch.GetTimestamp(),
                                0);
                            _lastError = null;
                        }

                        _frameReady.Set();
                    }
                }

                // Frame ถูก Dispose แล้วก่อน Recreate
                if (resizeRequired)
                {
                    lock (_gate)
                    {
                        if (_disposed || _pool is null || _device is null)
                            return;

                        if (frameWidth != _poolWidth ||
                            frameHeight != _poolHeight)
                        {
                            _pool.Recreate(
                                _device,
                                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                                3,
                                new Windows.Graphics.SizeInt32(
                                    frameWidth,
                                    frameHeight));

                            _poolWidth = frameWidth;
                            _poolHeight = frameHeight;

                            _latestFrame?.Dispose();
                            _latestFrame = null;

                            _consumedVersion = _frameVersion;
                            _lastError = null;
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _processing, 0);
            }
        }
        catch (Exception ex)
        {
            bool notify;

            lock (_gate)
            {
                notify = !_disposed;

                if (notify)
                    _lastError = ex;
            }

            if (notify)
                _frameReady.Set();
        }
        finally
        {
            lock (_gate)
            {
                _callbacksInFlight--;
                Monitor.PulseAll(_gate);
            }
        }
    }
    public Mat Capture(nint hwnd)
        => Capture(hwnd, CancellationToken.None);

    public Mat Capture(nint hwnd, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureInitialized(hwnd);

        var handles = new[] { _frameReady, token.WaitHandle };

        while (true)
        {
            token.ThrowIfCancellationRequested();

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_latestFrame is not null && _frameVersion > _consumedVersion)
                {
                    _consumedVersion = _frameVersion;
                    return _latestFrame.Clone();
                }

                if (_lastError is not null)
                    throw new InvalidOperationException("WGC frame conversion failed", _lastError);
            }

            int result = WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(5));

            if (result == WaitHandle.WaitTimeout)
            {
                long arrived = Interlocked.Read(ref _framesArrived);
                long processed = Interlocked.Read(ref _framesProcessed);
                long dropped = Interlocked.Read(ref _framesDroppedBusy);
                long first = Interlocked.Read(ref _firstFrameTimestamp);
                double elapsed = first == 0
                    ? 0
                    : (Stopwatch.GetTimestamp() - first) / (double)Stopwatch.Frequency;
                double fps = elapsed > 0 ? processed / elapsed : 0;

                throw new TimeoutException(
                    $"WGC did not deliver a new frame within 5 seconds; " +
                    $"arrived={arrived}, processed={processed}, droppedBusy={dropped}, " +
                    $"observedFps={fps:F1}, pool={_poolWidth}x{_poolHeight}");
            }

            token.ThrowIfCancellationRequested();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;

            if (_pool is not null)
                _pool.FrameArrived -= OnFrameArrived;

            // Callback อาจกำลังทำงานต่อหลัง await
            // รอให้ Callback ที่เริ่มไปแล้วทั้งหมดจบก่อน
            while (_callbacksInFlight > 0)
                Monitor.Wait(_gate);

            _session?.Dispose();
            _pool?.Dispose();
            (_device as IDisposable)?.Dispose();

            _session = null;
            _pool = null;
            _item = null;
            _device = null;

            _latestFrame?.Dispose();
            _latestFrame = null;
        }

        // ตั้ง Event เพื่อปลุก Capture ที่กำลังรอ
        // จงใจไม่ Dispose Event เพื่อหลีกเลี่ยง WaitHandle race
        _frameReady.Set();
    }
}


