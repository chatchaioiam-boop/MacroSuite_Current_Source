using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DMO_Visual_Macro.App.Services.Diagnostics;
using DMO_Visual_Macro.App.Services.Macro.States;
using DMO_Visual_Macro.App.Services.Windows;

namespace DMO_Visual_Macro.App.Services.Macro;

public sealed class MacroWorker
{
    readonly MacroContext _ctx;
    readonly DiagnosticsWriter _diag;

    public MacroWorker(MacroContext ctx, DiagnosticsWriter diag)
    {
        _ctx = ctx;
        _diag = diag;
    }

    public async Task RunAsync(CancellationToken token)
    {
        IMacroState state = new SearchState();
        string stopReason = "จบการทำงาน";

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!WindowFinder.IsWindow(_ctx.Hwnd)) { stopReason = "หน้าต่างเกมหาย"; break; }
                if (CornerStop()) { stopReason = "เมาส์อยู่มุมซ้ายบน"; break; }

                _ctx.Frame = _ctx.Capturer.Capture(_ctx.Hwnd);

                IMacroState? next = null;
                try
                {
                    next = await state.TickAsync(_ctx, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _diag.Log($"[{state.Name}] {ex.GetType().Name}: {ex.Message}");
                    _diag.DumpFrame(_ctx.Frame, "error", TimeSpan.FromSeconds(3));
                }

                if (next is not null) state = next;

                await Task.Delay(Math.Max(30, _ctx.Config.LoopDelay), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { stopReason = "ยกเลิกตามคำสั่ง"; }
        finally
        {
            _diag.Log($"หยุด: {stopReason} | เป้า {_ctx.TargetCount} โจมตี {_ctx.AttackCount} ตาย {_ctx.KillCount}");
            _ctx.SetStatus($"หยุด: {stopReason}");
            _ctx.Capturer.Dispose();
            _ctx.Matcher.Dispose();
            _diag.Prune(200);
        }
    }

    bool _armed;
    int _cornerHits;

    bool CornerStop()
    {
        if (!_ctx.Config.CornerStop) return false;
        if (!GetCursorPos(out var p)) return false;
        if (p.X > 2 || p.Y > 2) { _armed = true; _cornerHits = 0; return false; }
        if (!_armed) return false;
        return ++_cornerHits >= 3;
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
}