using System;
using System.Threading;
using System.Threading.Tasks;

namespace DMO_Visual_Macro.App.Services.Macro.States;

public sealed class Hp100State : IMacroState
{
    readonly HitCounter _hp100 = new(2, TimeSpan.FromMilliseconds(90));
    double _start;

    public string Name => "ยืนยัน HP100";

    public Task<IMacroState?> TickAsync(MacroContext ctx, CancellationToken token)
    {
        if (_start == 0) _start = ctx.Clock.Elapsed.TotalSeconds;

        if (_hp100.Register(ctx.MatchHp100))
        {
            ctx.SetStatus("ยืนยันเป้าแล้ว → โจมตี");
            return Task.FromResult<IMacroState?>(new AttackState());
        }

        if (ctx.Clock.Elapsed.TotalSeconds - _start > 8)
        {
            ctx.SetStatus("HP100 ไม่นิ่ง → กลับไปหาเป้า");
            return Task.FromResult<IMacroState?>(new SearchState());
        }
        return Task.FromResult<IMacroState?>(null);
    }
}