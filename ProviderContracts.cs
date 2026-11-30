using OpenCvSharp;

namespace DMO.VisualMacro.Services;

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
    void SendSequence(nint hwnd, string targetMode, string sequence, double keyDelay, CancellationToken token, Action<string> log);
}

public sealed class PrintWindowCaptureProvider : IWindowCaptureProvider
{
    public string Id => "print-window";
    public string DisplayName => "PrintWindow / PW_RENDERFULLCONTENT";
    public Mat Capture(nint hwnd) => BackgroundCapture.Capture(hwnd);
}

/// <summary>Preserves the project's tested background-input sequence; no SendInput/AMK path.</summary>
public sealed class WindowMessageInputProvider : IInputProvider
{
    public string Id => "window-message";
    public string DisplayName => "Win32 Window Message";
    public void SendSequence(nint hwnd, string targetMode, string sequence, double keyDelay, CancellationToken token, Action<string> log)
        => BackgroundInput.SendSequence(hwnd, targetMode, sequence, keyDelay, token, log);
}


public sealed class FallbackCaptureProvider : IWindowCaptureProvider, IDisposable
{
    private readonly IReadOnlyList<IWindowCaptureProvider> _providers;
    private readonly Action<string> _log;
    private readonly CaptureFrameHistory _history = new();
    private int _activeIndex;
    private bool _disposed;

    public FallbackCaptureProvider(
        IReadOnlyList<IWindowCaptureProvider> providers,
        Action<string> log)
    {
        if (providers.Count == 0)
            throw new ArgumentException("No capture providers are available", nameof(providers));

        _providers = providers;
        _log = log;
    }

    public string Id => "auto-fallback";
    public string DisplayName => "Automatic Capture Fallback";

    public Mat Capture(nint hwnd) => Capture(hwnd, CancellationToken.None);

    public Mat Capture(nint hwnd, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();

        var errors = new List<string>();

        for (int offset = 0; offset < _providers.Count; offset++)
        {
            token.ThrowIfCancellationRequested();

            int index = (_activeIndex + offset) % _providers.Count;
            var provider = _providers[index];

            try
            {
                using var frame = provider.Capture(hwnd, token);

                token.ThrowIfCancellationRequested();

                if (frame.Empty())
                    throw new InvalidOperationException("empty frame");

                var quality = CaptureQualityAnalyzer.Analyze(frame);
                if (!quality.IsUsable)
                    throw new InvalidOperationException(
                        $"quality gate rejected frame: {quality.Status}; {quality.Detail}");

                var result = frame.Clone();
                var history = _history.Observe(provider.Id, result);

                if (history.Consecutive >= 8)
                    _log($"Capture warning [{provider.Id}]: same frame repeated {history.Consecutive + 1} times; retained to avoid false rejection of static scenes");

                if (index != _activeIndex)
                    _log($"Capture fallback switched to {provider.DisplayName}");

                _activeIndex = index;
                return result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{provider.Id}: {ex.Message}");
            }
        }

        token.ThrowIfCancellationRequested();

        throw new AggregateException(
            "All capture providers failed",
            errors.Select(x => new InvalidOperationException(x)));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        foreach (var provider in _providers)
        {
            if (provider is IDisposable disposable)
                disposable.Dispose();
        }
    }
}
public static class ProviderRegistry
{
    private static readonly IReadOnlyDictionary<string, Func<IWindowCaptureProvider>> Capture =
        new Dictionary<string, Func<IWindowCaptureProvider>>(StringComparer.OrdinalIgnoreCase)
        {
            ["print-window"] = () => new PrintWindowCaptureProvider(),
            ["gdi-bitblt"] = () => new GdiBitBltCaptureProvider(),
            ["windows-graphics-capture"] = () => new WindowsGraphicsCaptureProvider()
        };

    private static readonly IReadOnlyDictionary<string, Func<IInputProvider>> Input =
        new Dictionary<string, Func<IInputProvider>>(StringComparer.OrdinalIgnoreCase)
        {
            ["window-message"] = () => new WindowMessageInputProvider(),
            ["post-message"] = () => new PostMessageInputProvider()
        };

    public static IWindowCaptureProvider GetCapture(string id) =>
        Capture.TryGetValue(id, out var factory)
            ? factory()
            : throw new NotSupportedException($"Capture Provider '{id}' has no installed adapter");

    public static IInputProvider GetInput(string id) =>
        id.Equals("directinput-hook", StringComparison.OrdinalIgnoreCase)
            ? new DirectInputHookInputProvider()
            : Input.TryGetValue(id, out var factory)
                ? factory()
                : throw new NotSupportedException($"Input Provider '{id}' has no installed adapter");

    public static IReadOnlyCollection<IWindowCaptureProvider> CaptureProviders =>
        Capture.Values.Select(factory => factory()).ToArray();

    public static IReadOnlyCollection<IInputProvider> InputProviders =>
        Input.Values.Select(factory => factory()).ToArray();

    public static IWindowCaptureProvider CreateCaptureSelection(
        CapabilityReport report,
        string preference,
        Action<string> log)
    {
        var ids = report.Checks
            .Where(x => x.Category == "Capture" && x.Selectable)
            .Select(x =>
                x.Provider.StartsWith("PrintWindow", StringComparison.Ordinal) ? "print-window" :
                (x.Provider.StartsWith("GDI BitBlt", StringComparison.Ordinal) ||
                 x.Provider.StartsWith("GDI / BitBlt", StringComparison.Ordinal)) ? "gdi-bitblt" :
                x.Provider.StartsWith("Windows Graphics Capture", StringComparison.Ordinal) ? "windows-graphics-capture" :
                x.Provider.StartsWith("DXGI Desktop Duplication", StringComparison.Ordinal) ? "dxgi-duplication" : "")
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (preference != "auto")
            ids = ids.Where(x => x.Equals(preference, StringComparison.OrdinalIgnoreCase)).ToList();
        else if (!string.IsNullOrWhiteSpace(report.CaptureProvider))
            ids = ids.OrderBy(x => x.Equals(report.CaptureProvider, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();

        if (ids.Count == 0)
            throw new NotSupportedException("No verified capture provider is available for the selected preference");

        var providers = new List<IWindowCaptureProvider>();

        try
        {
            foreach (var id in ids)
                providers.Add(GetCapture(id));

            return new FallbackCaptureProvider(providers, log);
        }
        catch
        {
            foreach (var provider in providers)
                if (provider is IDisposable disposable)
                    disposable.Dispose();

            throw;
        }
    }
}