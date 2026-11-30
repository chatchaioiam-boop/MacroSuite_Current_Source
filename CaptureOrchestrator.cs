using MacroSuite.Capture.Abstractions;
using MacroSuite.Capture.Gdi;
using MacroSuite.Capture.Windows;
using MacroSuite.Capture.Gdi;
using MacroSuite.Capture.Windows;
using MacroSuite.Diagnostics;
using MacroSuite.Contracts;

namespace MacroSuite.App.Services;

public sealed class CaptureOrchestrator : IAsyncDisposable
{
    readonly DiagGate _gate = DiagGate.Default;
    ICaptureProvider? _active;
    CaptureRequest? _request;
    ICaptureSink? _sink;
    int _recoveries;

    public CaptureBackend? ActiveBackend => _active?.Backend;
    public DiagReport? LastReport { get; private set; }
    public event EventHandler<string>? StatusChanged;

    public async Task StartAsync(nint hwnd, int fps, ICaptureSink sink, CancellationToken ct)
    {
        await StopAsync();
        LastReport = await _gate.EvaluateAsync(hwnd, ct);
        _sink = sink;
        _request = new CaptureRequest(hwnd, fps, false);

        var order = LastReport.WgcAllowed
            ? new[] { CaptureBackend.WindowsGraphicsCapture, CaptureBackend.GdiBitBlt }
            : new[] { CaptureBackend.GdiBitBlt };

        Exception? last = null;
        foreach (var b in order)
        {
            try
            {
                _active = b == CaptureBackend.WindowsGraphicsCapture
                    ? new WindowsCaptureProvider()
                    : new GdiBitBltProvider();

                _active.Faulted += OnFault;
                await _active.StartAsync(_request, sink, ct);
                StatusChanged?.Invoke(this, $"กำลังจับภาพด้วย {b} (verdict {LastReport.Verdict})");
                return;
            }
            catch (Exception e)
            {
                last = e;
                if (_active is not null) { _active.Faulted -= OnFault; await _active.DisposeAsync(); }
                _active = null;
            }
        }
        throw new InvalidOperationException("ทุก backend ล้มเหลว", last);
    }

    async void OnFault(object? s, CaptureFault f)
    {
        StatusChanged?.Invoke(this, $"[{f.Backend}] {f.Code}: {f.Message}");
        if (!f.Recoverable || _request is null || _sink is null || _active is null) return;
        if (f.Backend != CaptureBackend.WindowsGraphicsCapture) return;
        if (++_recoveries > 3) return;

        var req = _request; var sink = _sink;
        await StopAsync();
        try
        {
            _active = new GdiBitBltProvider();
            _active.Faulted += OnFault;
            await _active.StartAsync(req, sink, CancellationToken.None);
            StatusChanged?.Invoke(this, "สลับไป GDI fallback แล้ว");
        }
        catch (Exception e) { StatusChanged?.Invoke(this, "fallback ล้มเหลว: " + e.Message); }
    }

    public async Task StopAsync()
    {
        if (_active is null) return;
        _active.Faulted -= OnFault;
        await _active.DisposeAsync();
        _active = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}