namespace MacroSuite.App.Macro;

public abstract record MacroEvent(long AtMs);
public sealed record KeyEvent(long AtMs, int Vk, bool Down, bool Extended) : MacroEvent(AtMs);
public sealed record MouseMoveEvent(long AtMs, int X, int Y) : MacroEvent(AtMs);
public sealed record MouseButtonEvent(long AtMs, int Button, bool Down) : MacroEvent(AtMs);
public sealed record WheelEvent(long AtMs, int Delta) : MacroEvent(AtMs);

public sealed class MacroDocument
{
    public string Name { get; set; } = "untitled";
    public List<MacroEvent> Events { get; } = new();
    public int LoopCount { get; set; } = 1;
    public int JitterMs { get; set; }
    public double SpeedScale { get; set; } = 1.0;
    public int StartDelayMs { get; set; } = 800;
    public long DurationMs => Events.Count == 0 ? 0 : Events.Max(e => e.AtMs);
}