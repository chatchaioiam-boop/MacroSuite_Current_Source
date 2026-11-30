namespace MacroSuite.Capture.Abstractions;

public enum CaptureBackend { WindowsGraphicsCapture, GdiBitBlt }

[Flags]
public enum CaptureCapabilities
{
    None = 0,
    OccludedWindow = 1,
    MinimizedWindow = 2,
    HardwareCursor = 4,
    PerMonitorDpi = 8,
    ZeroCopy = 16,
    NoBorderArtifact = 32,
}

/// pointer valid only during the synchronous callback. Sink must copy.
public readonly struct FrameView
{
    public readonly nint Data;
    public readonly int Width;
    public readonly int Height;
    public readonly int Stride;
    public readonly long TimestampTicks;
    public readonly ulong FrameId;

    public FrameView(nint data, int w, int h, int stride, long ts, ulong id)
    { Data = data; Width = w; Height = h; Stride = stride; TimestampTicks = ts; FrameId = id; }
}

public interface ICaptureSink { void OnFrame(in FrameView frame); }

public sealed record CaptureRequest(nint Hwnd, int TargetFps, bool IncludeCursor);

public sealed record CaptureFault(CaptureBackend Backend, string Code, string Message, bool Recoverable);

public interface ICaptureProvider : IAsyncDisposable
{
    CaptureBackend Backend { get; }
    CaptureCapabilities Capabilities { get; }
    bool IsRunning { get; }
    event EventHandler<CaptureFault>? Faulted;
    Task StartAsync(CaptureRequest request, ICaptureSink sink, CancellationToken ct);
    Task StopAsync();
}