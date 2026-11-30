using MacroSuite.Capture.Abstractions;

namespace MacroSuite.Contracts;

public enum DiagSeverity { Info, Warning, Blocker }

public enum DiagVerdict { PreflightPassed, Degraded, Unsupported, Verified }

public sealed record DiagFinding(string Code, DiagSeverity Severity, string Message, string? Hint);

public sealed record DiagContext(nint Hwnd);

public sealed record DiagReport(
    DiagVerdict Verdict,
    CaptureBackend Pref,
    IReadOnlyList<DiagFinding> Findings)
{
    // PreflightPassed means probes found no blocker; only a real frame can verify capture.
    public bool WgcAllowed => !Findings.Any(x => x.Severity == DiagSeverity.Blocker);
    // GDI does not require D3D; block it only when the target/window policy makes capture unsafe or unavailable.
    public bool GdiAllowed => !Findings.Any(x => x.Code is
        "DWM_NO_WINDOW" or "DWM_CLOAKED" or "DWM_MINIMIZED" or "DWM_DISPLAY_AFFINITY");
}

public interface IDiagnosticProbe
{
    string Name { get; }
    Task<IReadOnlyList<DiagFinding>> RunAsync(DiagContext ctx, CancellationToken ct);
}