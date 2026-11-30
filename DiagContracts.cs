using MacroSuite.Capture.Abstractions;

namespace MacroSuite.Contracts;

public enum DiagSeverity { Info, Warning, Blocker }

public enum DiagVerdict { Verified, Degraded, Unsupported }

public sealed record DiagFinding(string Code, DiagSeverity Severity, string Message, string? Hint);

public sealed record DiagContext(nint Hwnd);

public sealed record DiagReport(
    DiagVerdict Verdict,
    CaptureBackend Pref,
    IReadOnlyList<DiagFinding> Findings)
{
    public bool WgcAllowed => Verdict == DiagVerdict.Verified;
    public bool GdiAllowed => Verdict != DiagVerdict.Unsupported;
}

public interface IDiagnosticProbe
{
    string Name { get; }
    Task<IReadOnlyList<DiagFinding>> RunAsync(DiagContext ctx, CancellationToken ct);
}