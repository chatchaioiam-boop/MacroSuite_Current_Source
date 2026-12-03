namespace DMO.VisualMacro.Models;

public sealed class AppConfig
{
    public int ConfigVersion { get; set; } = 3;
    public string WindowTitle { get; set; } = "Client Version";
    public string WindowClass { get; set; } = "";
    public int WindowPid { get; set; }
    public string WindowExe { get; set; } = "";
    public string SendTarget { get; set; } = "fallback"; // main / child / both / fallback
    public string SearchTemplate { get; set; } = "";
    public string Hp100Template { get; set; } = "";
    public string Hp0Template { get; set; } = "";
    public string TargetKey { get; set; } = "TAB";
    public string AttackKey { get; set; } = "1";
    public string[] AttackKeys { get; set; } = Array.Empty<string>();
    public bool CounterEnabled { get; set; }
    public int CounterTarget { get; set; } = 10;
    public double Threshold { get; set; } = 0.80;
    public double LoopDelay { get; set; } = 0.12;
    public double KeyDelay { get; set; } = 0.04;
    public double AttackRepeatIntervalSeconds { get; set; } = 2.0;
    public bool CornerStop { get; set; } = true;
    public bool KeepTopmost { get; set; }
    public string CaptureProvider { get; set; } = "auto";
    public string InputProvider { get; set; } = "directinput-hook";
}
