using System.Runtime.InteropServices;
using OpenCvSharp;
using MacroSuite.Capture.Abstractions;

namespace DMO.VisualMacro.Services;

/// <summary>
/// Adapts the push-based MacroSuite CaptureOrchestrator to the legacy pull-based
/// IWindowCaptureProvider contract used by MacroWorker. The callback copies each
/// BGRA frame before the provider releases its frame memory, then exposes the
/// latest BGR Mat to the worker.
/// </summary>
public sealed class MacroSuiteCaptureProviderAdapter : IWindowCaptureProvider, ICaptureSink, IDisposable
{
    readonly MacroSuite.App.Services.CaptureOrchestrator _orchestrator = new();
    readonly object _gate = new();
    readonly AutoResetEvent _frameReady = new(false);
    Mat? _latest;
    Task? _startTask;
    nint _hwnd;
    bool _disposed;

    public string Id => "macrosuite-orchestrator";
    public string DisplayName => "MacroSuite WGC / GDI CaptureOrchestrator";

    public Mat Capture(nint hwnd) => Capture(hwnd, CancellationToken.None);

    public Mat Capture(nint hwnd, CancellationToken token)
    {
        EnsureStarted(hwnd, token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_latest is not null)
                {
                    var result = _latest;
                    _latest = null;
                    return result;
                }
            }

            int signaled = WaitHandle.WaitAny(new[] { _frameReady, token.WaitHandle });
            if (signaled == 1) token.ThrowIfCancellationRequested();
        }
    }

    void EnsureStarted(nint hwnd, CancellationToken token)
    {
        Task start;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_startTask is null)
            {
                _hwnd = hwnd;
                _orchestrator.StatusChanged += OnStatusChanged;
                _startTask = Task.Run(() => _orchestrator.StartAsync(hwnd, 30, this, token), token);
            }
            else if (_hwnd != hwnd)
            {
                throw new InvalidOperationException("Capture adapter already belongs to a different HWND");
            }
            start = _startTask;
        }
        start.GetAwaiter().GetResult();
    }

    void OnStatusChanged(object? sender, string message)
    {
        // Status is available through the orchestrator; MacroWorker remains the owner
        // of user-facing log messages and does not need UI-thread callbacks here.
    }

    public void OnFrame(in FrameView frame)
    {
        if (frame.Data == 0 || frame.Width <= 0 || frame.Height <= 0 ||
            frame.Stride < checked(frame.Width * 4))
            throw new InvalidDataException("MacroSuite capture returned an invalid BGRA FrameView");

        using var bgra = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
        int rowBytes = checked(frame.Width * 4);
        int destinationStride = checked((int)bgra.Step());
        var rowBuffer = new byte[rowBytes];
        for (int y = 0; y < frame.Height; y++)
        {
            nint source = IntPtr.Add(frame.Data, checked(y * frame.Stride));
            nint destination = IntPtr.Add(bgra.Data, checked(y * destinationStride));
            Marshal.Copy(source, rowBuffer, 0, rowBytes);
            Marshal.Copy(rowBuffer, 0, destination, rowBytes);
        }

        var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);

        Mat? previous;
        lock (_gate)
        {
            if (_disposed) { bgr.Dispose(); return; }
            previous = _latest;
            _latest = bgr;
        }
        previous?.Dispose();
        _frameReady.Set();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _latest?.Dispose();
            _latest = null;
        }

        try { _orchestrator.StatusChanged -= OnStatusChanged; } catch { }
        try { _orchestrator.StopAsync().GetAwaiter().GetResult(); } catch { }
        try { _orchestrator.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        _frameReady.Set();
        _frameReady.Dispose();
    }
}