using MacroSuite.Capture.Abstractions;

namespace MacroSuite.App.Services;

public sealed class CompositeSink : ICaptureSink
{
    readonly ICaptureSink[] _sinks;
    public CompositeSink(params ICaptureSink[] sinks) => _sinks = sinks;
    public void OnFrame(in FrameView f)
    { foreach (var s in _sinks) { try { s.OnFrame(in f); } catch { } } }
}