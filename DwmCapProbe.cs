using System.Runtime.InteropServices;
using MacroSuite.Contracts;

namespace MacroSuite.Diagnostics;

public sealed class DwmCapProbe : IDiagnosticProbe
{
    public string Name => "DwmCap";

    const int DWMWA_CLOAKED = 14;
    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("dwmapi.dll")] static extern int DwmIsCompositionEnabled(out bool enabled);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RECT value, int size);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll")] static extern nint GetShellWindow();

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int L, T, R, B; }

    public Task<IReadOnlyList<DiagFinding>> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var f = new List<DiagFinding>();

        if (ctx.Hwnd == 0 || !IsWindowVisible(ctx.Hwnd))
        {
            f.Add(new("DWM_NO_WINDOW", DiagSeverity.Blocker, "ไม่มี HWND ที่มองเห็นได้", "เลือกหน้าต่างเป้าหมายก่อน"));
            return Task.FromResult<IReadOnlyList<DiagFinding>>(f);
        }

        DwmIsCompositionEnabled(out bool comp);
        if (!comp)
            f.Add(new("DWM_COMPOSITION_OFF", DiagSeverity.Blocker,
                "DWM composition ปิดอยู่", "WGC ต้องใช้ composition; เปิด Aero หรือใช้ GDI"));

        if (DwmGetWindowAttribute(ctx.Hwnd, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0)
            f.Add(new("DWM_CLOAKED", DiagSeverity.Blocker,
                $"หน้าต่างถูก cloaked (flag={cloaked})",
                "มักเป็น UWP/ทับซ้อน virtual desktop — WGC จะได้เฟรมว่าง ใช้ GDI แทน"));

        int ex = GetWindowLong(ctx.Hwnd, GWL_EXSTYLE);
        if ((ex & WS_EX_NOREDIRECTIONBITMAP) != 0)
            f.Add(new("DWM_NO_REDIRECTION", DiagSeverity.Warning,
                "หน้าต่างใช้ WS_EX_NOREDIRECTIONBITMAP (DirectComposition ล้วน)",
                "BitBlt จาก window DC อาจได้ภาพดำ; WGC ยังใช้ได้"));
        if ((ex & WS_EX_LAYERED) != 0)
            f.Add(new("DWM_LAYERED", DiagSeverity.Warning,
                "หน้าต่างเป็น layered window", "ต้องใช้ PW_RENDERFULLCONTENT ถ้า fallback ไป GDI"));
        if ((ex & WS_EX_TRANSPARENT) != 0)
            f.Add(new("DWM_CLICK_THROUGH", DiagSeverity.Info,
                "หน้าต่างเป็น click-through", "SendInput จะไม่ถึงเป้า ต้องใช้ PostMessage"));

        if (IsIconic(ctx.Hwnd))
            f.Add(new("DWM_MINIMIZED", DiagSeverity.Warning,
                "หน้าต่างย่ออยู่", "WGC จะค้างเฟรมเดิม; orchestrator จะสลับไป GDI"));

        if (GetWindowDisplayAffinity(ctx.Hwnd, out uint aff) == 0 && aff != 0)
            f.Add(new("DWM_DISPLAY_AFFINITY", DiagSeverity.Warning,
                $"display affinity = 0x{aff:X}",
                "WDA_EXCLUDEFROMCAPTURE ทำให้ WGC ได้ภาพดำ ต้องใช้ GDI หรือ PrintWindow"));

        if (DwmGetWindowAttribute(ctx.Hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT ext, Marshal.SizeOf<RECT>()) == 0
            && GetWindowRect(ctx.Hwnd, out RECT raw))
        {
            int dl = Math.Abs(ext.L - raw.L), dt = Math.Abs(ext.T - raw.T);
            if (dl > 2 || dt > 2)
                f.Add(new("DWM_SHADOW_INSET", DiagSeverity.Info,
                    $"ขอบเงา DWM เยื้อง {dl},{dt}px",
                    "crop ตาม extended frame bounds ไม่ใช่ GetWindowRect"));
        }

        if (ctx.Hwnd == GetShellWindow())
            f.Add(new("DWM_SHELL", DiagSeverity.Warning, "เป้าหมายคือ desktop shell", "พิจารณา capture ทั้ง monitor"));

        return Task.FromResult<IReadOnlyList<DiagFinding>>(f);
    }
}