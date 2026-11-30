using System.Diagnostics;
using MacroSuite.InputTesting;

namespace MacroSuite.App.Macro;

public enum PlayState { Idle, Playing, Paused, Stopped }

public sealed class MacroPlayer
{
    readonly Random _rng = new();
    CancellationTokenSource? _cts;
    readonly ManualResetEventSlim _gate = new(true);
    public PlayState State { get; private set; } = PlayState.Idle;
    public event EventHandler<string>? Log;

    public async Task PlayAsync(MacroDocument doc, nint hwnd, DeliveryMode mode, bool requireForeground)
    {
        if (State == PlayState.Playing) return;
        _cts = new CancellationTokenSource();
        _gate.Set();
        State = PlayState.Playing;

        try
        {
            var ev = doc.Events.OrderBy(e => e.AtMs).ToArray();
            double scale = Math.Clamp(doc.SpeedScale, 0.25, 4.0);
            if (doc.StartDelayMs > 0) await Task.Delay(doc.StartDelayMs, _cts.Token);

            int loops = doc.LoopCount == 0 ? int.MaxValue : doc.LoopCount;
            for (int lap = 0; lap < loops && !_cts.IsCancellationRequested; lap++)
            {
                var sw = Stopwatch.StartNew();

                foreach (var e in ev)
                {
                    long jitter = doc.JitterMs > 0 ? _rng.Next(-doc.JitterMs, doc.JitterMs + 1) : 0;
                    long target = Math.Max(0, (long)(e.AtMs / scale) + jitter);

                    while (sw.ElapsedMilliseconds < target)
                    {
                        if (_cts.IsCancellationRequested) break;
                        _gate.Wait(_cts.Token);
                        int rest = (int)(target - sw.ElapsedMilliseconds);
                        if (rest <= 0) break;
                        await Task.Delay(Math.Min(rest, 4), _cts.Token);
                    }
                    if (_cts.IsCancellationRequested) break;

                    if (requireForeground && !InputBuilder.IsForeground(hwnd))
                    { Log?.Invoke(this, "เป้าไม่ได้เป็น foreground — หยุด"); break; }

                    Dispatch(e, mode, hwnd);
                }
                if (requireForeground && !InputBuilder.IsForeground(hwnd)) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log?.Invoke(this, "play error: " + ex.Message); }
        finally { State = PlayState.Stopped; _gate.Set(); Log?.Invoke(this, "จบการเล่น"); }
    }

    void Dispatch(MacroEvent e, DeliveryMode mode, nint hwnd)
    {
        switch (e)
        {
            case KeyEvent k: InputBuilder.Key(k.Vk, k.Down, k.Extended); break;
            case MouseMoveEvent m:
                InputBuilder.MouseMoveAbs(m.X, m.Y);
                if (mode == DeliveryMode.SendInput) InputBuilder.MoveCursor(m.X, m.Y);
                break;
            case MouseButtonEvent b: InputBuilder.MouseButton(b.Button, b.Down); break;
            case WheelEvent w: InputBuilder.Wheel(w.Delta); break;
        }
        InputBuilder.Flush(mode, hwnd);
    }

    public void Pause() { if (State == PlayState.Playing) { State = PlayState.Paused; _gate.Reset(); } }
    public void Resume() { if (State == PlayState.Paused) { State = PlayState.Playing; _gate.Set(); } }
    public void Stop() { _cts?.Cancel(); _gate.Set(); State = PlayState.Idle; }
}