using System.IO;
using DMO.VisualMacro.Models;

namespace DMO.VisualMacro.Services;

public sealed record ProviderCheck(string Category, string Provider, string Status, string Detail, bool Selectable);
public sealed record CapabilityReport(string CaptureProvider, string InputProvider, IReadOnlyList<ProviderCheck> Checks, DateTime ScannedAt);

/// <summary>Runtime capability discovery. A provider is selectable only after its real probe succeeds.
/// API availability is deliberately reported separately from application-level acceptance.</summary>
public static class CapabilityScanner
{
    public static CapabilityReport Scan(GameWindowInfo? window, AppConfig config)
    {
        var checks = new List<ProviderCheck>();
        string capture = "none", input = "none";
        if (window is null)
        {
            checks.Add(new("Window", "Selected window", "UNAVAILABLE", "ไม่พบหน้าต่างที่ตรงกับ Profile", false));
            return new(capture, input, checks, DateTime.Now);
        }

        checks.Add(new("Window", "Win32 top-level HWND", "VERIFIED", $"{window.Title} · PID {window.ProcessId} · {window.Width}×{window.Height}", true));

        // Probe real providers. Prefer WGC, then GDI BitBlt, then PrintWindow.
        // A provider is selectable only after repeated frames pass quality checks.
        ProbeCapture(new WindowsGraphicsCaptureProvider(), window.Handle, checks, ref capture);
        ProbeCapture(new GdiBitBltCaptureProvider(), window.Handle, checks, ref capture);
        ProbeCapture(new PrintWindowCaptureProvider(), window.Handle, checks, ref capture);

        // DXGI Desktop Duplication has no adapter in this build.
        checks.Add(new("Capture", "DXGI Desktop Duplication", "NOT IMPLEMENTED", "ยังไม่มี adapter ในรุ่นนี้", false));

        try
        {
            var targets = WindowFinder.GetInputTargets(window.Handle, "main");
            if (targets.Count > 0 && targets[0] == window.Handle)
            {
                input = "window-message";
                checks.Add(new("Input", "Win32 Window Message · Main HWND", "AVAILABLE", "HWND ใช้งานได้; การตรวจนี้ไม่ส่งปุ่มและไม่ยืนยันว่าเกมรับ Input", true));
            }
        }
        catch (Exception ex) { checks.Add(new("Input", "Win32 Window Message · Main HWND", "FAILED", ex.Message, false)); }

        try
        {
            var child = WindowFinder.GetInputTargets(window.Handle, "child");
            bool hasChild = child.Count > 0 && child[0] != window.Handle;
            checks.Add(new("Input", "Win32 Window Message · Child HWND", hasChild ? "AVAILABLE" : "UNAVAILABLE", hasChild ? $"พบ Child HWND {child.Count} รายการเป้าหมาย" : "ไม่พบ Child HWND ที่เข้าเงื่อนไข", hasChild));
            checks.Add(new("Input", "Main + Child", hasChild ? "AVAILABLE" : "UNAVAILABLE", hasChild ? "ส่งไปยัง Main และ Child ได้ตามโหมดที่กำหนด" : "ต้องมี Child HWND ก่อน", hasChild));
        }
        catch (Exception ex) { checks.Add(new("Input", "Win32 Window Message · Child HWND", "FAILED", ex.Message, false)); }

        checks.Add(new("Input", "PostMessage (experimental)", "API AVAILABLE", "ส่ง WM_KEYDOWN/WM_KEYUP ได้ แต่ไม่ยืนยันว่าแอปประมวลผล; ไม่ถูกเลือกอัตโนมัติ", true));
        checks.Add(new("Input", "UI Automation", "NOT IMPLEMENTED", "ยังไม่มี provider adapter; เหมาะกับ control มาตรฐานมากกว่าเกม", false));
        checks.Add(new("Input", "Foreground Input", "DISABLED BY POLICY", "ไม่เปิดใช้เป็น fallback อัตโนมัติ เพื่อรักษาการทำงานเบื้องหลังและไม่ใช้ SendInput", false));
        bool hookDllReady = Environment.Is64BitProcess && File.Exists(Path.Combine(AppContext.BaseDirectory, "DmoHookPipe.dll"));
        checks.Add(new("Input", "DirectInput Hook (MinHook)", hookDllReady ? "MODULE AVAILABLE" : "NOT BUILT",
            hookDllReady ? "มี x64 hook DLL; ใช้ได้เฉพาะเกมที่อ่าน keyboard state ผ่าน DirectInput และต้องทดสอบกับเกมจริง" : "ต้อง Build native x64 DLL ด้วย build_release.ps1; ไม่ได้ใช้ SendInput", hookDllReady));
        checks.Add(new("Input", "Raw Input / Device API", "NOT IMPLEMENTED", "Raw Input ไม่ใช่ช่องทางส่ง Input ทั่วไป; adapter นี้ยังไม่รองรับเกมที่อ่าน WM_INPUT โดยตรง", false));

        if (!string.IsNullOrWhiteSpace(config.CaptureProvider) && config.CaptureProvider != "auto")
        {
            var requested = checks.FirstOrDefault(x => x.Category == "Capture" &&
                ((config.CaptureProvider == "print-window" && x.Provider.StartsWith("PrintWindow", StringComparison.Ordinal)) ||
                 (config.CaptureProvider == "gdi-bitblt" && (x.Provider.StartsWith("GDI BitBlt", StringComparison.Ordinal) || x.Provider.StartsWith("GDI / BitBlt", StringComparison.Ordinal))) ||
                 (config.CaptureProvider == "windows-graphics-capture" && x.Provider.StartsWith("Windows Graphics Capture", StringComparison.Ordinal)) ||
                 (config.CaptureProvider == "dxgi-duplication" && x.Provider.StartsWith("DXGI Desktop Duplication", StringComparison.Ordinal))));
            capture = requested?.Selectable == true ? config.CaptureProvider : "none";
        }
        if (!string.IsNullOrWhiteSpace(config.InputProvider) && config.InputProvider != "auto")
        {
            var requestedInput = checks.FirstOrDefault(x => x.Category == "Input" &&
                ((config.InputProvider == "window-message" && x.Provider.StartsWith("Win32 Window Message · Main", StringComparison.Ordinal)) ||
                 (config.InputProvider == "post-message" && x.Provider.StartsWith("PostMessage", StringComparison.Ordinal)) ||
                 (config.InputProvider == "directinput-hook" && x.Provider.StartsWith("DirectInput Hook", StringComparison.Ordinal))));
            input = requestedInput?.Selectable == true ? config.InputProvider : "none";
        }
        return new(capture, input, checks, DateTime.Now);
    }

    private static void ProbeCapture(
        IWindowCaptureProvider provider,
        nint hwnd,
        List<ProviderCheck> checks,
        ref string selected)
    {
        var scores = new List<double>();
        var failures = new List<string>();

        try
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    using var frame = provider.Capture(hwnd);
                    var quality = CaptureQualityAnalyzer.Analyze(frame);

                    if (!quality.IsUsable)
                        failures.Add($"sample {i + 1}: {quality.Status}");
                    else
                        scores.Add(quality.Score);
                }
                catch (Exception ex)
                {
                    failures.Add($"sample {i + 1}: {ex.Message}");
                }

                if (i < 2)
                    Thread.Sleep(35);
            }
        }
        finally
        {
            if (provider is IDisposable disposable)
                disposable.Dispose();
        }

        double average = scores.Count == 0 ? 0 : scores.Average();
        bool selectable = scores.Count >= 2 && average >= 18;
        string status = selectable
            ? (average >= 35 ? "QUALITY VERIFIED" : "LOW QUALITY")
            : "FAILED";

        string detail =
            $"Valid frames {scores.Count}/3 · mean quality {average:F1}/100" +
            (failures.Count > 0 ? " · " + string.Join("; ", failures) : "") +
            "; semantic correctness still requires visual inspection";

        checks.Add(new("Capture", provider.DisplayName, status, detail, selectable));

        // Stable policy order: WGC primary, GDI BitBlt fallback, PrintWindow last.
        static int Priority(string id) => id switch
        {
            "windows-graphics-capture" => 0,
            "gdi-bitblt" => 1,
            "print-window" => 2,
            _ => 99
        };

        if (selectable &&
            (selected == "none" || Priority(provider.Id) < Priority(selected)))
        {
            selected = provider.Id;
        }
    }
}
