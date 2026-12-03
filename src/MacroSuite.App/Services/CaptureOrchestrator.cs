using System.IO;
using MacroSuite.Capture.Abstractions;
using MacroSuite.Capture.Gdi;
using MacroSuite.Capture.Windows;
using MacroSuite.Diagnostics;
using MacroSuite.Contracts;

namespace MacroSuite.App.Services;

public sealed class CaptureOrchestrator : IAsyncDisposable
{
    readonly DiagGate _gate = DiagGate.Default;
    readonly SemaphoreSlim _lifecycle = new(1, 1);
    ICaptureProvider? _active;
    CaptureRequest? _request;
    ICaptureSink? _sink;
    CancellationToken _runToken;
    int _recoveries;
    bool _disposed;

    public CaptureBackend? ActiveBackend => _active?.Backend;
    public DiagReport? LastReport { get; private set; }
    public event EventHandler<string>? StatusChanged;

    public async Task StartAsync(nint hwnd, int fps, ICaptureSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sink);
        await _lifecycle.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            await StopCoreAsync();

            LastReport = await _gate.EvaluateAsync(hwnd, ct);
            _sink = sink;
            _request = new CaptureRequest(hwnd, Math.Clamp(fps, 1, 120), false);
            _runToken = ct;
            _recoveries = 0;

            var order = new List<CaptureBackend>(2);
            if (LastReport.WgcAllowed)
                order.Add(CaptureBackend.WindowsGraphicsCapture);
            if (LastReport.GdiAllowed)
                order.Add(CaptureBackend.GdiBitBlt);
            if (order.Count == 0)
            {
                _request = null;
                _sink = null;
                throw new InvalidOperationException("Diagnostics ไม่อนุญาตให้ใช้ทั้ง WGC และ GDI กับหน้าต่างนี้");
            }

            Exception? last = null;
            foreach (var backend in order)
            {
                ct.ThrowIfCancellationRequested();
                ICaptureProvider provider = backend == CaptureBackend.WindowsGraphicsCapture
                    ? new WindowsCaptureProvider()
                    : new GdiBitBltProvider();

                _active = provider;
                provider.Faulted += OnFault;
                try
                {
                    await StartAndVerifyAsync(provider, _request, sink, ct);
                    StatusChanged?.Invoke(this,
                        $"กำลังจับภาพด้วย {backend}; preflight={LastReport.Verdict}; runtime=first-frame-received");
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    provider.Faulted -= OnFault;
                    if (ReferenceEquals(_active, provider)) _active = null;
                    await provider.DisposeAsync();
                    if (ct.IsCancellationRequested) throw;
                    StatusChanged?.Invoke(this, $"{backend} เริ่มจับภาพ/รับเฟรมแรกไม่สำเร็จ: {ex.Message}");
                }
            }

            _request = null;
            _sink = null;
            throw new InvalidOperationException("ทุก capture backend เริ่มทำงานหรือส่งเฟรมแรกไม่สำเร็จ", last);
        }
        finally { _lifecycle.Release(); }
    }

    static async Task StartAndVerifyAsync(
        ICaptureProvider provider, CaptureRequest request, ICaptureSink sink, CancellationToken ct)
    {
        var verifiedSink = new FirstFrameSink(sink);
        await provider.StartAsync(request, verifiedSink, ct);
        await verifiedSink.WaitForFirstFrameAsync(TimeSpan.FromSeconds(4), ct);
    }

    async void OnFault(object? sender, CaptureFault fault)
    {
        StatusChanged?.Invoke(this, $"[{fault.Backend}] {fault.Code}: {fault.Message}");
        if (!fault.Recoverable || fault.Backend != CaptureBackend.WindowsGraphicsCapture)
            return;
        if (LastReport?.GdiAllowed != true)
        {
            StatusChanged?.Invoke(this, "WGC มีปัญหา แต่ DwmCap ไม่อนุญาต GDI fallback สำหรับหน้าต่างนี้");
            return;
        }

        try
        {
            await _lifecycle.WaitAsync(_runToken);
            try
            {
                if (_disposed || _runToken.IsCancellationRequested ||
                    sender is not ICaptureProvider failed ||
                    !ReferenceEquals(failed, _active) ||
                    _request is null || _sink is null || _recoveries >= 1)
                    return;

                _recoveries++;
                var request = _request;
                var sink = _sink;
                await StopActiveCoreAsync();

                var fallback = new GdiBitBltProvider();
                _active = fallback;
                fallback.Faulted += OnFault;
                try
                {
                    await StartAndVerifyAsync(fallback, request, sink, _runToken);
                    StatusChanged?.Invoke(this, "WGC มีปัญหา; GDI fallback เริ่มทำงานและส่งเฟรมแรกแล้ว");
                }
                catch (Exception ex)
                {
                    fallback.Faulted -= OnFault;
                    if (ReferenceEquals(_active, fallback)) _active = null;
                    await fallback.DisposeAsync();
                    _request = null;
                    _sink = null;
                    StatusChanged?.Invoke(this, "GDI fallback ล้มเหลว: " + ex.Message);
                }
            }
            finally { _lifecycle.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { StatusChanged?.Invoke(this, "Capture recovery error: " + ex.Message); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _lifecycle.Release(); }
    }

    async Task StopCoreAsync()
    {
        await StopActiveCoreAsync();
        _request = null;
        _sink = null;
        _runToken = CancellationToken.None;
        _recoveries = 0;
    }

    async Task StopActiveCoreAsync()
    {
        var active = _active;
        _active = null;
        if (active is null) return;
        active.Faulted -= OnFault;
        await active.DisposeAsync();
    }

    void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CaptureOrchestrator));
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopCoreAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    sealed class FirstFrameSink : ICaptureSink
    {
        readonly ICaptureSink _inner;
        readonly TaskCompletionSource<bool> _firstFrame =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FirstFrameSink(ICaptureSink inner) => _inner = inner;

        public void OnFrame(in FrameView frame)
        {
            if (frame.Data == 0 || frame.Width <= 0 || frame.Height <= 0 ||
                frame.Stride < checked(frame.Width * 4))
                throw new InvalidDataException("Capture provider ส่ง FrameView ที่ไม่ถูกต้อง");

            _inner.OnFrame(in frame);
            _firstFrame.TrySetResult(true);
        }

        public async Task WaitForFirstFrameAsync(TimeSpan timeout, CancellationToken ct)
        {
            var delay = Task.Delay(timeout, ct);
            var completed = await Task.WhenAny(_firstFrame.Task, delay);
            ct.ThrowIfCancellationRequested();
            if (completed != _firstFrame.Task)
                throw new TimeoutException($"ไม่ได้รับเฟรมแรกภายใน {timeout.TotalSeconds:F0} วินาที");
            await _firstFrame.Task;
        }
    }
}
