using System.Runtime.InteropServices;
using System.Threading;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.App.Services;

/// latest-wins preview: คัดลอกเฟรมล่าสุดลง scratch แล้ว post ครั้งเดียวต่อรอบ UI
public sealed class PreviewSink : ICaptureSink
{
    readonly Image _target;
    readonly Dispatcher _dispatcher;
    WriteableBitmap? _bmp;
    byte[]? _scratch;
    int _queued;
    long _dropped, _shown;

    public long Dropped => Interlocked.Read(ref _dropped);
    public long Shown => Interlocked.Read(ref _shown);

    public PreviewSink(Image target, Dispatcher dispatcher)
    { _target = target; _dispatcher = dispatcher; }

    public void OnFrame(in FrameView frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return;

        if (_bmp is null || _bmp.PixelWidth != frame.Width || _bmp.PixelHeight != frame.Height)
        {
            if (Interlocked.CompareExchange(ref _queued, 1, 0) != 0) { Interlocked.Increment(ref _dropped); return; }
            int w = frame.Width, h = frame.Height;
            _dispatcher.BeginInvoke(() => { EnsureBitmap(w, h); Interlocked.Exchange(ref _queued, 0); });
            return;
        }

        int need = frame.Stride * frame.Height;
        if (_scratch is null || _scratch.Length < need) _scratch = new byte[need];
        Marshal.Copy(frame.Data, _scratch, 0, need);

        if (Interlocked.CompareExchange(ref _queued, 1, 0) != 0)
        { Interlocked.Increment(ref _dropped); return; }

        int fw = frame.Width, fh = frame.Height, fs = frame.Stride;
        var src = _scratch;
        _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                if (_bmp is not null && _bmp.PixelWidth == fw && _bmp.PixelHeight == fh)
                {
                    _bmp.WritePixels(new System.Windows.Int32Rect(0, 0, fw, fh), src, fs, 0);
                    Interlocked.Increment(ref _shown);
                }
            }
            finally { Interlocked.Exchange(ref _queued, 0); }
        });
    }

    void EnsureBitmap(int w, int h)
    {
        _bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        _target.Source = _bmp;
    }
}