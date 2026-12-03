using MacroSuite.Contracts;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.Diagnostics;

public sealed class DiagGate
{
    readonly IDiagnosticProbe[] _probes;

    public DiagGate(params IDiagnosticProbe[] probes) => _probes = probes;
    public static DiagGate Default => new(new DmoDiagProbe(), new DwmCapProbe());

    public async Task<DiagReport> EvaluateAsync(nint hwnd, CancellationToken ct = default)
    {
        var all = new List<DiagFinding>();
        foreach (var p in _probes)
            all.AddRange(await p.RunAsync(new DiagContext(hwnd), ct));

        var blockers = all.Count(x => x.Severity == DiagSeverity.Blocker);
        var verdict = blockers > 0 ? DiagVerdict.Unsupported
            : all.Any(x => x.Severity == DiagSeverity.Warning) ? DiagVerdict.Degraded
            : DiagVerdict.PreflightPassed;

        return new DiagReport(verdict, CaptureBackend.WindowsGraphicsCapture, all);
    }
}