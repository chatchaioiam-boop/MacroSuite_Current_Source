using System;
using System.Diagnostics;
using DMO_Visual_Macro.App.Models;
using DMO_Visual_Macro.App.Services.Capture;
using DMO_Visual_Macro.App.Services.Diagnostics;
using DMO_Visual_Macro.App.Services.Input;
using DMO_Visual_Macro.App.Services.Matching;
using OpenCvSharp;

namespace DMO_Visual_Macro.App.Services.Macro;

public sealed class MacroContext
{
    public required nint Hwnd { get; init; }
    public required MacroConfig Config { get; init; }
    public required ScreenCapturer Capturer { get; init; }
    public required InputSender Sender { get; init; }
    public required TemplateMatcher Matcher { get; init; }
    public required DiagnosticsWriter Diagnostics { get; init; }
    public required Stopwatch Clock { get; init; }
    public required Action<string> SetStatus { get; init; }

    public int TargetCount { get; set; }
    public int AttackCount { get; set; }
    public int KillCount { get; set; }
    public double LastTabAt { get; set; }
    public DateTime LastHp0Report { get; set; } = DateTime.MinValue;

    public Mat? Frame { get; set; }

    public bool MatchHp100 => Frame is not null && Matcher.Match(Frame, Config.Hp100Template, Config.MatchThreshold);
    public bool MatchHp0 => Frame is not null && Matcher.Match(Frame, Config.Hp0Template, Config.MatchThreshold);
}