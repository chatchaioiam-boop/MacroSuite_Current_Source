namespace DMO.VisualMacro.Services;

/// <summary>Optional injected DirectInput keyboard-state overlay. It never uses SendInput.</summary>
public sealed class DirectInputHookInputProvider : IInputProvider, IDisposable
{
    private readonly HookBridge _bridge = new();
    public string Id => "directinput-hook";
    public string DisplayName => "DirectInput Hook · injected device-state overlay";
    public void SendSequence(nint hwnd, string targetMode, string sequence, double keyDelay, CancellationToken token, Action<string> log)
        => _bridge.SendSequence(hwnd, sequence, keyDelay, token, log);
    public void Dispose() => _bridge.Dispose();
}
