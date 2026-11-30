using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.App.Services;

/// <summary>
/// Bounded latest-frame preview sink. Capture callbacks only validate and copy
/// the borrowed frame; resize/JPEG encoding and WebView2 publication run off-thread.
/// </summary>
public sealed class PreviewSink : ICaptureSink, IAsyncDisposable
{
    const int MaxFrameBytes = 256 * 1024 * 1024;
    const int MaxPreviewWidth = 960;
    const int PreviewIntervalMs = 200;

    sealed record PendingFrame(
        byte[] Pixels, int Width, int Height, int Stride,
        double CaptureFps, ulong FrameId, long TotalFrames, string Timestamp);

    readonly Func<object, Task> _publish;
    readonly Action<string> _error;
    readonly Func<string> _backend;
    readonly AutoResetEvent _signal = new(false);
    readonly CancellationTokenSource _stop = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Task _worker;
    readonly object _gate = new();

    PendingFrame? _pending;
    long _lastPreviewTicks, _lastStatsTicks, _framesSinceStats, _totalFrames;
    double _captureFps;
    int _disposed;

    public PreviewSink(Func<object, Task> publish, Action<string> error, Func<string> backend)
    {
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
        _error = error ?? throw new ArgumentNullException(nameof(error));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _worker = Task.Run(WorkerLoop);
    }

    public void OnFrame(in FrameView frame)
    {
        if (Volatile.Read(ref _disposed) != 0 || frame.Data == 0 ||
            frame.Width <= 0 || frame.Height <= 0 || frame.Stride <= 0)
            return;

        int bytes, minimumStride;
        try
        {
            minimumStride = checked(frame.Width * 4);
            bytes = checked(frame.Stride * frame.Height);
            if (frame.Stride < minimumStride || bytes <= 0 || bytes > MaxFrameBytes) return;
        }
        catch (OverflowException) { return; }

        long now = _clock.ElapsedTicks;
        long total = Interlocked.Increment(ref _totalFrames);
        double fps;
        lock (_gate)
        {
            _framesSinceStats++;
            long elapsed = now - _lastStatsTicks;
            if (elapsed >= Stopwatch.Frequency)
            {
                _captureFps = _framesSinceStats * (double)Stopwatch.Frequency / elapsed;
                _framesSinceStats = 0;
                _lastStatsTicks = now;
            }

            fps = _captureFps;
            if (now - _lastPreviewTicks < Stopwatch.Frequency * PreviewIntervalMs / 1000)
                return;
            _lastPreviewTicks = now;
        }

        try
        {
            // FrameView.Data is borrowed and valid only until this callback returns.
            var pixels = new byte[bytes];
            Marshal.Copy(frame.Data, pixels, 0, bytes);
            var pending = new PendingFrame(
                pixels, frame.Width, frame.Height, frame.Stride, fps,
                frame.FrameId, total, DateTime.Now.ToString("HH:mm:ss.fff"));

            lock (_gate) _pending = pending; // latest wins; never queue an unbounded backlog
            _signal.Set();
        }
        catch (Exception ex)
        {
            try { _error("Preview frame copy failed: " + ex.Message); } catch { }
        }
    }

    async Task WorkerLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                _signal.WaitOne(250);
                if (_stop.IsCancellationRequested) break;

                PendingFrame? frame;
                lock (_gate)
                {
                    frame = _pending;
                    _pending = null;
                }
                if (frame is null) continue;

                try
                {
                    var source = BitmapSource.Create(
                        frame.Width, frame.Height, 96, 96,
                        PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
                    BitmapSource image = source;
                    if (frame.Width > MaxPreviewWidth)
                    {
                        image = new TransformedBitmap(
                            source, new ScaleTransform((double)MaxPreviewWidth / frame.Width,
                                                       (double)MaxPreviewWidth / frame.Width));
                    }
                    image.Freeze();

                    var encoder = new JpegBitmapEncoder { QualityLevel = 65 };
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var stream = new MemoryStream();
                    encoder.Save(stream);

                    await _publish(new
                    {
                        image = "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray()),
                        width = frame.Width,
                        height = frame.Height,
                        captureFps = Math.Round(frame.CaptureFps, 1),
                        frameId = frame.FrameId,
                        timestamp = frame.Timestamp,
                        backend = _backend(),
                        totalFrames = frame.TotalFrames
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    try { _error("Preview encode failed: " + ex.Message); } catch { }
                }
            }
        }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _signal.Set();
        try { await _worker.ConfigureAwait(false); } catch { }
        lock (_gate) _pending = null;
        _signal.Dispose();
        _stop.Dispose();
    }
}
