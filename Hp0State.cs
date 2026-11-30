using System;
using System.Threading;
using System.Threading.Tasks;

namespace DMO_Visual_Macro.App.Services.Macro.States;

public sealed class Hp0State : IMacroState
{
    readonly HitCounter _hp0 = new(2, TimeSpan.FromMilliseconds(90));
    double _start;

    public string Name => "ยืนยัน HP0";

    public Task<IMacroState?> TickAsync(MacroContext ctx, CancellationToken token)
    {
        if (_start == 0) _start = ctx.Clock.Elapsed.TotalSeconds;

        if (_hp0.Register(ctx.MatchHp0))
        {
            ctx.KillCount++;
            ctx.SetStatus($"ยืนยันตายแล้ว (รวม {ctx.KillCount})");
            return Task.FromResult<IMacroState?>(new SearchState());
        }

        if (ctx.Clock.Elapsed.TotalSeconds - _start > 10)
        {
            ctx.SetStatus("HP0 ไม่มา → กลับไปหาเป้า");
            return Task.FromResult<IMacroState?>(new SearchState());
        }

        if ((DateTime.UtcNow - ctx.LastHp0Report).TotalSeconds >= 3)
        {
            ctx.LastHp0Report = DateTime.UtcNow;
            ctx.SetStatus($"{Name}: รอผล {_hp0.Hits}/2");
        }
        return Task.FromResult<IMacroState?>(null);
    }
}