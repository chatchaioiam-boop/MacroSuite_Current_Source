using OpenCvSharp;

namespace DMO.VisualMacro.Services;

/// <summary>
/// Minimal compatibility contracts retained for MacroWorker. Capture is supplied
/// only by MacroSuiteCaptureProviderAdapter; legacy capture-provider implementations
/// remain in source but are excluded from the active application build.
/// </summary>
public interface IWindowCaptureProvider
{
    string Id { get; }
    string DisplayName { get; }
    Mat Capture(nint hwnd);

    Mat Capture(nint hwnd, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Capture(hwnd);
    }
}

public interface IInputProvider
{
    string Id { get; }
    string DisplayName { get; }
    void SendSequence(nint hwnd, string targetMode, string sequence, double keyDelay,
        CancellationToken token, Action<string> log);
}

public sealed class WindowMessageInputProvider : IInputProvider
{
    public string Id => "window-message";
    public string DisplayName => "Win32 Window Message";

    public void SendSequence(nint hwnd, string targetMode, string sequence, double keyDelay,
        CancellationToken token, Action<string> log) =>
        BackgroundInput.SendSequence(hwnd, targetMode, sequence, keyDelay, token, log);
}

public static class ProviderRegistry
{
    static readonly IReadOnlyDictionary<string, Func<IInputProvider>> Input =
        new Dictionary<string, Func<IInputProvider>>(StringComparer.OrdinalIgnoreCase)
        {
            ["window-message"] = () => new WindowMessageInputProvider(),
            ["post-message"] = () => new PostMessageInputProvider(),
            ["directinput-hook"] = () => new DirectInputHookInputProvider()
        };

    public static IInputProvider GetInput(string id) =>
        Input.TryGetValue(id, out var factory)
            ? factory()
            : throw new NotSupportedException($"Input Provider '{id}' has no installed adapter");
}
