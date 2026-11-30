using System.Threading;
using System.Threading.Tasks;

namespace DMO_Visual_Macro.App.Services.Macro.States;

public sealed class AttackState : IMacroState
{
    public string Name => "โจมตี";

    public async Task<IMacroState?> TickAsync(MacroContext ctx, CancellationToken token)
    {
        if (ctx.Config.AttackKeys.Length == 0)
        {
            ctx.SetStatus("ยังไม่ได้ตั้งปุ่มโจมตี");
            return new SearchState();
        }

        ctx.AttackCount++;
        ctx.SetStatus($"{Name}: ชุดที่ {ctx.AttackCount}");

        bool ok = await ctx.Sender.SendChordAsync(ctx.Hwnd, ctx.Config.InputMethod,
            ctx.Config.AttackKeys, ctx.Config.HoldMs, ctx.Config.KeyDelay, token).ConfigureAwait(false);

        return ok ? new Hp0State() : new SearchState();
    }
}