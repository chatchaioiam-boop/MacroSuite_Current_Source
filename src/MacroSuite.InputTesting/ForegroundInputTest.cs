using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MacroSuite.InputTesting;

public enum InputPath { SendInput, PostMessage, SendMessage, ProcessAccess }

/// <summary>
/// Accepted means the Windows API accepted/queued the operation.
/// Observed is only true when a documented observable result exists; null means
/// game-side delivery was not measured.
/// </summary>
public sealed record InputProbeResult(
    InputPath Path,
    bool Accepted,
    bool? Observed,
    double LatencyMs,
    string? Note);

public sealed class ForegroundInputTest
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32.dll")] static extern bool PostMessage(nint h, uint m, nint w, nint l);
    [DllImport("user32.dll", SetLastError = true)] static extern nint SendMessageTimeout(nint h, uint m, nint w, nint l, uint flags, uint timeoutMs, out nint result);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] static extern bool IsWindow(nint h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint h, int i);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);

    const uint WM_MOUSEMOVE = 0x0200;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x20;
    const uint SMTO_ABORTIFHUNG = 0x0002;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    public async Task<IReadOnlyList<InputProbeResult>> RunAsync(nint hwnd, CancellationToken ct)
    {
        var results = new List<InputProbeResult>();

        if (!IsWindow(hwnd))
        {
            results.Add(new(InputPath.SendInput, false, null, 0, "HWND ไม่ถูกต้อง"));
            return results;
        }

        ct.ThrowIfCancellationRequested();
        if (!GetWindowRect(hwnd, out var rc))
        {
            results.Add(new(InputPath.SendInput, false, null, 0, "GetWindowRect ล้มเหลว"));
            return results;
        }

        int cx = (rc.L + rc.R) / 2, cy = (rc.T + rc.B) / 2;
        bool hasCursor = GetCursorPos(out POINT cursorBefore);

        var sw = Stopwatch.StartNew();
        bool posted = PostMessage(hwnd, WM_MOUSEMOVE, 0, MakeLParam(8, 8));
        sw.Stop();
        results.Add(new(InputPath.PostMessage, posted, null, sw.Elapsed.TotalMilliseconds,
            posted ? "API ยอมรับข้อความเข้าคิว; ยังไม่ได้สังเกตการประมวลผลฝั่งเกม" : "PostMessage ปฏิเสธข้อความ"));

        ct.ThrowIfCancellationRequested();
        sw.Restart();
        bool responded = SendMessageTimeout(hwnd, WM_MOUSEMOVE, 0, MakeLParam(8, 8),
            SMTO_ABORTIFHUNG, 2000, out _) != 0;
        sw.Stop();
        results.Add(new(InputPath.SendMessage, responded, responded, sw.Elapsed.TotalMilliseconds,
            responded
                ? "WndProc ของหน้าต่างตอบกลับแล้ว; ไม่ได้ยืนยันว่า logic ภายในเกมนำ input ไปใช้"
                : "WndProc ไม่ตอบภายใน 2 วินาที หรือข้อความถูกปฏิเสธ"));

        ct.ThrowIfCancellationRequested();
        bool fgOk = GetForegroundWindow() == hwnd || SetForegroundWindow(hwnd);
        if (!fgOk)
        {
            results.Add(new(InputPath.SendInput, false, null, 0,
                "ตั้ง foreground ไม่ได้ (Foreground Lock) — ต้องมี input จริง 1 ครั้งก่อน"));
        }
        else if ((GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TRANSPARENT) != 0)
        {
            results.Add(new(InputPath.SendInput, false, null, 0, "หน้าต่าง click-through (WS_EX_TRANSPARENT)"));
        }
        else
        {
            sw.Restart();
            InputBuilder.MouseMoveAbs(cx, cy);
            bool accepted = InputBuilder.Flush(DeliveryMode.SendInput, hwnd);
            sw.Stop();
            results.Add(new(InputPath.SendInput, accepted, null, sw.Elapsed.TotalMilliseconds,
                accepted
                    ? "SendInput ยอมรับ event ครบ; ยังไม่ได้สังเกตผลที่เกมได้รับ"
                    : "SendInput ยอมรับ event ไม่ครบ"));
            if (hasCursor) SetCursorPos(cursorBefore.X, cursorBefore.Y);
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        nint proc = OpenProcess(0x1000, false, pid);
        if (proc != 0)
        {
            CloseHandle(proc);
            results.Add(new(InputPath.ProcessAccess, true, null, 0,
                "เปิด process ด้วย QUERY_LIMITED_INFORMATION ได้; ไม่ใช่หลักฐานการส่ง input"));
        }
        else results.Add(new(InputPath.ProcessAccess, false, null, 0,
            "OpenProcess ถูกปฏิเสธ — เป้าอาจสูงกว่า integrity, ต้องรัน elevated"));

        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        return results;
    }

    static nint MakeLParam(int lo, int hi) => (hi << 16) | (lo & 0xFFFF);
}
