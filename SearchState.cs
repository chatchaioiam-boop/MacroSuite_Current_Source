using System;
using System.Threading;
using System.Threading.Tasks;

namespace DMO_Visual_Macro.App.Services.Macro.States;

public sealed class SearchState : IMacroState
{
    readonly HitCounter _hp100 = new(2, TimeSpan.FromMilliseconds(90));
    public string Name => "ค้นหาเป้า";

    public async Task<IMacroState?> TickAsync(MacroContext ctx, CancellationToken token)
    {
        if (ctx.Frame is null || ctx.Frame.Empty())
        {
            ctx.SetStatus($"{Name}: จับภาพไม่ได้");
            ctx.Diagnostics.DumpFrame(ctx.Frame, "capture_fail", TimeSpan.FromSeconds(5));
            return null;
        }

        double now = ctx.Clock.Elapsed.TotalSeconds;

        if (ctx.Config.TargetKey.Length > 0 && now - ctx.LastTabAt >= ctx.Config.TabInterval)
        {
            ctx.LastTabAt = now;
            ctx.TargetCount++;
            ctx.SetStatus($"{Name}: กด TAB (#{ctx.TargetCount})");

            await ctx.Sender.SendChordAsync(ctx.Hwnd, ctx.Config.InputMethod,
                ctx.Config.TargetKey, ctx.Config.HoldMs, ctx.Config.KeyDelay, token).ConfigureAwait(false);

            await Task.Delay(120, token).ConfigureAwait(false);
            return null;
        }

        if (_hp100.Register(ctx.MatchHp100))
        {
            _hp100.Reset();
            ctx.SetStatus("เจอเป้า (HP100)");
            return new Hp100State();
        }

        return null;
    }
}