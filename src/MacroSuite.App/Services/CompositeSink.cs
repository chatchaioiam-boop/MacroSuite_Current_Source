using MacroSuite.Capture.Abstractions;

namespace MacroSuite.App.Services;

public sealed class CompositeSink : ICaptureSink
{
    readonly ICaptureSink?[] _sinks;
    readonly Action<string>? _onError;

    public CompositeSink(Action<string>? onError, params ICaptureSink[] sinks)
    {
        _onError = onError;
        _sinks = sinks;
    }

    public void OnFrame(in FrameView frame)
    {
        for (int i = 0; i < _sinks.Length; i++)
        {
            var sink = _sinks[i];
            if (sink is null) continue;
            try { sink.OnFrame(in frame); }
            catch (Exception ex)
            {
                _sinks[i] = null;
                try { _onError?.Invoke($"Capture output {sink.GetType().Name} disabled after error: {ex.Message}"); }
                catch { }
            }
        }
    }
}
