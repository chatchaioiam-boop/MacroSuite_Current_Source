using System.Threading;
using System.Threading.Tasks;

namespace DMO_Visual_Macro.App.Services.Macro;

public interface IMacroState
{
    string Name { get; }
    Task<IMacroState?> TickAsync(MacroContext ctx, CancellationToken token);
}