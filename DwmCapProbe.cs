using System.Runtime.InteropServices;
using MacroSuite.Contracts;

namespace MacroSuite.Diagnostics;

public sealed class DwmCapProbe : IDiagnosticProbe
{
    public string Name => "DwmCap";

    const int DWMWA_CLOAKED = 14;
    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    const int GWL_EXSTYLE = -20;
    const long WS_EX_LAYERED = 0x00080000L;
    const long WS_EX_NOREDIRECTIONBITMAP = 0x00200000L;
    const long WS_EX_TRANSPARENT = 0x00000020L;

    [DllImport("dwmapi.dll", PreserveSig = true)] static extern int DwmIsCompositionEnabled(out bool enabled);
    [DllImport("dwmapi.dll", PreserveSig = true)] static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll", PreserveSig = true)] static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RECT value, int size);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll")] static extern nint GetShellWindow();

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int L, T, R, B; }

    public Task<IReadOnlyList<DiagFinding>> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var findings = new List<DiagFinding>();

        if (ctx.Hwnd == 0 || !IsWindow(ctx.Hwnd) || !IsWindowVisible(ctx.Hwnd))
        {
            findings.Add(new("DWM_NO_WINDOW", DiagSeverity.Blocker,
                "ไม่มี HWND ที่ใช้งานได้หรือหน้าต่างไม่มองเห็น", "เลือกหน้าต่างเป้าหมายก่อน"));
            return Task.FromResult<IReadOnlyList<DiagFinding>>(findings);
        }

        int compositionHr = DwmIsCompositionEnabled(out bool compositionEnabled);
        if (compositionHr < 0)
        {
            findings.Add(new("DWM_COMPOSITION_QUERY_FAILED", DiagSeverity.Warning,
                $"ตรวจสอบ DWM composition ไม่สำเร็จ (HRESULT 0x{compositionHr:X8})",
                "ผล preflight ไม่สมบูรณ์ ต้องยืนยันด้วยการเริ่ม WGC และรับเฟรมจริง"));
        }
        else if (!compositionEnabled)
        {
            findings.Add(new("DWM_COMPOSITION_OFF", DiagSeverity.Blocker,
                "DWM composition ปิดอยู่", "WGC อาจใช้ไม่ได้; ตรวจสอบ Windows composition ก่อน"));
        }

        if (DwmGetWindowAttribute(ctx.Hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            findings.Add(new("DWM_CLOAKED", DiagSeverity.Blocker,
                $"หน้าต่างถูก cloaked (flag={cloaked})",
                "หน้าต่างที่ถูก cloaked อาจไม่ส่งเฟรมที่ใช้งานได้"));

        long exStyle = GetWindowLongPtr(ctx.Hwnd, GWL_EXSTYLE).ToInt64();
        if ((exStyle & WS_EX_NOREDIRECTIONBITMAP) != 0)
            findings.Add(new("DWM_NO_REDIRECTION", DiagSeverity.Warning,
                "หน้าต่างใช้ WS_EX_NOREDIRECTIONBITMAP",
                "BitBlt จาก window DC อาจได้ภาพดำ; ให้ตรวจสอบผล WGC จริง"));
        if ((exStyle & WS_EX_LAYERED) != 0)
            findings.Add(new("DWM_LAYERED", DiagSeverity.Warning,
                "หน้าต่างเป็น layered window", "ตรวจสอบคุณภาพเฟรมก่อนเลือก fallback"));
        if ((exStyle & WS_EX_TRANSPARENT) != 0)
            findings.Add(new("DWM_CLICK_THROUGH", DiagSeverity.Info,
                "หน้าต่างเป็น click-through", "สถานะนี้ไม่ยืนยันว่าเส้นทางอินพุตส่งถึงเป้าหมาย"));

        if (IsIconic(ctx.Hwnd))
            findings.Add(new("DWM_MINIMIZED", DiagSeverity.Warning,
                "หน้าต่างถูกย่ออยู่", "ต้องตรวจสอบว่า WGC ยังส่งเฟรมใหม่หรือไม่"));

        if (GetWindowDisplayAffinity(ctx.Hwnd, out uint affinity) && affinity != 0)
            findings.Add(new("DWM_DISPLAY_AFFINITY", DiagSeverity.Warning,
                $"display affinity = 0x{affinity:X}",
                "นโยบาย display affinity อาจจำกัดการจับภาพ; ตรวจสอบเฟรมจริงก่อนเลือก backend"));

        if (DwmGetWindowAttribute(ctx.Hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                out RECT extended, Marshal.SizeOf<RECT>()) == 0
            && GetWindowRect(ctx.Hwnd, out RECT raw))
        {
            int dx = Math.Abs(extended.L - raw.L);
            int dy = Math.Abs(extended.T - raw.T);
            if (dx > 2 || dy > 2)
                findings.Add(new("DWM_FRAME_BOUNDS_OFFSET", DiagSeverity.Info,
                    $"ขอบหน้าต่างต่างจาก extended frame bounds {dx},{dy}px",
                    "ใช้ข้อมูล bounds ที่ตรงกับวิธี capture"));
        }

        if (ctx.Hwnd == GetShellWindow())
            findings.Add(new("DWM_SHELL", DiagSeverity.Warning,
                "เป้าหมายคือ desktop shell", "พิจารณา capture ทั้ง monitor แทน window capture"));

        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DiagFinding>>(findings);
    }
}
