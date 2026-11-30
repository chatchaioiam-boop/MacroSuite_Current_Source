using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DMO.VisualMacro.Models;

namespace DMO.VisualMacro.Services;

public static class WindowFinder
{
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    public static List<GameWindowInfo> EnumerateTopLevel()
    {
        var list = new List<GameWindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd)) return true;
                var title = ReadText(hwnd);
                if (string.IsNullOrWhiteSpace(title) || !GetWindowRect(hwnd, out var r)) return true;
                int w = r.Right-r.Left, h = r.Bottom-r.Top;
                if (w < 100 || h < 80) return true;
                uint pid; GetWindowThreadProcessId(hwnd, out pid);
                string exe = "";
                try { exe = Process.GetProcessById((int)pid).MainModule?.FileName is string p ? Path.GetFileName(p) : ""; } catch { }
                list.Add(new GameWindowInfo(hwnd, title, ReadClass(hwnd), (int)pid, exe, w, h));
            }
            catch { }
            return true;
        }, 0);
        return list;
    }

    public static GameWindowInfo? Find(AppConfig cfg)
    {
        var windows = EnumerateTopLevel();

        bool hasExe = !string.IsNullOrWhiteSpace(cfg.WindowExe);
        bool hasClass = !string.IsNullOrWhiteSpace(cfg.WindowClass);
        bool hasTitle = !string.IsNullOrWhiteSpace(cfg.WindowTitle);
        bool hasStableIdentity = hasExe || hasClass || hasTitle;

        // PID changes whenever the game process is restarted, so it must not
        // prevent a match when the stable window identity still matches.
        if (!hasStableIdentity)
            return cfg.WindowPid > 0
                ? windows.FirstOrDefault(x => x.ProcessId == cfg.WindowPid)
                : null;

        string titleFilter = cfg.WindowTitle?.Trim() ?? "";
        bool isDmoClientTitle = titleFilter.StartsWith(
            "Client Version", StringComparison.OrdinalIgnoreCase);

        var candidates = windows.Where(x =>
            (!hasExe || x.Executable.Equals(cfg.WindowExe, StringComparison.OrdinalIgnoreCase)) &&
            (!hasClass || x.ClassName.Equals(cfg.WindowClass, StringComparison.OrdinalIgnoreCase)) &&
            (!hasTitle || (isDmoClientTitle
                ? x.Title.StartsWith("Client Version", StringComparison.OrdinalIgnoreCase)
                : x.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        // Prefer the remembered PID when it is still valid; otherwise select
        // the first window matching the stable identity.
        return candidates
            .OrderByDescending(x => cfg.WindowPid > 0 && x.ProcessId == cfg.WindowPid)
            .FirstOrDefault();
    }

    public static IReadOnlyList<nint> GetInputTargets(nint hwnd, string mode)
    {
        var children = new List<(long Area, nint Hwnd)>();
        EnumChildWindows(hwnd, (child, _) =>
        {
            try
            {
                if (IsWindowVisible(child) && GetWindowRect(child, out var r))
                {
                    long w = r.Right-r.Left, h = r.Bottom-r.Top;
                    if (w > 50 && h > 50) children.Add((w*h, child));
                }
            }
            catch { }
            return true;
        }, 0);
        var childHwnd = children.OrderByDescending(x => x.Area).Select(x => x.Hwnd).FirstOrDefault();
        return mode.ToLowerInvariant() switch
        {
            "child" when childHwnd != 0 => new[] { childHwnd },
            "both" when childHwnd != 0 => new[] { hwnd, childHwnd },
            "fallback" when childHwnd != 0 => new[] { hwnd, childHwnd },
            _ => new[] { hwnd }
        };
    }

    public static string ReadText(nint hwnd) { var b = new StringBuilder(512); GetWindowTextW(hwnd,b,b.Capacity); return b.ToString(); }
    public static string ReadClass(nint hwnd) { var b = new StringBuilder(256); GetClassNameW(hwnd,b,b.Capacity); return b.ToString(); }
}
