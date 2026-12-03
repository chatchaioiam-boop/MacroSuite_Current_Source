using System.Runtime.InteropServices;
using DMO.VisualMacro.Models;
using OpenCvSharp;
using MacroSuite.App.Services;

namespace DMO.VisualMacro.Services;

public sealed class MacroWorker
{
    private readonly AppConfig _cfg;
    private readonly CancellationToken _token;
    private readonly Action<string> _log;
    private readonly Action<string,int,int> _status;
    private readonly Action<VisionTelemetry>? _telemetry;
    private readonly Action<int,int>? _counterStatus;
    private int _counter;
    private readonly IWindowCaptureProvider _captureProvider;
    private readonly IInputProvider _inputProvider;
    private readonly bool _ownsCaptureProvider;
    private readonly bool _ownsInputProvider;
    private int _attackCount,_targetCount;
    private const int RequiredHits=2;
    private const double TabInterval=1.5;
    private const double Hp100TimeoutSeconds=12.0;

    private const int MaxConsecutiveCaptureFailures=30;

    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X,Y; }

    public MacroWorker(AppConfig cfg,CancellationToken token,Action<string> log,Action<string,int,int> status,Action<VisionTelemetry>? telemetry=null,IWindowCaptureProvider? captureProvider=null,IInputProvider? inputProvider=null,Action<int,int>? counterStatus=null)
    {
        _cfg=cfg;_token=token;_log=log;_status=status;_telemetry=telemetry;_counterStatus=counterStatus;
        _ownsCaptureProvider = captureProvider is null || captureProvider is MacroSuiteCaptureProviderAdapter;
        _ownsInputProvider = inputProvider is null;
        _captureProvider = captureProvider ?? new MacroSuiteCaptureProviderAdapter(_log);
        string inputId = string.IsNullOrWhiteSpace(cfg.InputProvider) ||
            cfg.InputProvider.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "window-message" : cfg.InputProvider;
        _inputProvider = inputProvider ?? ProviderRegistry.GetInput(inputId);
    }

    private void SendAttackKeys(nint hwnd)
    {
        var keys = _cfg.AttackKeys is { Length: > 0 } ? _cfg.AttackKeys : new[] { _cfg.AttackKey };
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            _inputProvider.SendSequence(hwnd, _cfg.SendTarget, key, _cfg.KeyDelay, _token, _log);
        }
    }

    private void CountConfirmedHp0(nint hwnd)
    {
        if (!_cfg.CounterEnabled) return;
        int target = Math.Clamp(_cfg.CounterTarget, 1, 9999);
        _counter++;
        _counterStatus?.Invoke(_counter, target);
        _log($"Counter HP0: {_counter}/{target}");
        if (_counter < target) return;
        _log($"Counter ครบ {target} รอบ → ส่งชุดปุ่ม 7, 8, F7, F8");
        foreach (string key in new[] { "7", "8", "F7", "F8" })
            _inputProvider.SendSequence(hwnd, _cfg.SendTarget, key, _cfg.KeyDelay, _token, _log);
        _counter = 0;
        _counterStatus?.Invoke(_counter, target);
        _log("Counter เริ่มนับรอบใหม่");
    }

    private bool CornerStop()
    {
        if(!_cfg.CornerStop) return false;
        return GetCursorPos(out var p) && p.X<=2 && p.Y<=2;
    }
    private void Wait(double seconds)
    {
        _token.ThrowIfCancellationRequested();
        _token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Max(0,seconds)));
        _token.ThrowIfCancellationRequested();
    }

    public Task RunAsync() => Task.Run(Run,_token);

    private void Run()
    {
        try { RunCore(); }
        finally
        {
            if (_ownsCaptureProvider && _captureProvider is IDisposable captureDisposable)
            {
                try { captureDisposable.Dispose(); }
                catch (Exception ex) { _log("Capture provider shutdown warning: " + ex.Message); }
            }
            if (_ownsInputProvider && _inputProvider is IDisposable inputDisposable)
            {
                try { inputDisposable.Dispose(); }
                catch (Exception ex) { _log("Input provider shutdown warning: " + ex.Message); }
            }
        }
    }

    private void RunCore()
    {
        var window=WindowFinder.Find(_cfg);
        if(window is null) { _log("ไม่พบหน้าต่างเกมตามเงื่อนไขที่ตั้งไว้");return; }
        nint hwnd=window.Handle;
        _log($"เชื่อมต่อ {window.Title} | PID {window.ProcessId} | HWND=0x{hwnd.ToInt64():X}");
        foreach(var (name,path) in new[]{("search_tpl",_cfg.SearchTemplate),("hp100_tpl",_cfg.Hp100Template),("hp0_tpl",_cfg.Hp0Template)})
        {
            try { TemplateMatcher.ValidateTemplate(path, name); }
            catch(Exception ex) { _log($"Template {name} ไม่พร้อมใช้งาน: {ex.Message}; หยุด Macro"); return; }
        }

        string state="SEARCH";
        int searchHits=0,hp100Hits=0,hp0Hits=0;
        double lastTab=-TabInterval,report=0; // Match Python baseline: send the first TAB immediately.
        double lastTelemetry=-1;
        double stateEnteredAt=0;
        double lastAttackAt=0;
        int captureFailures=0;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        _log("เริ่มระบบ SEARCH → CHECK HP100 → ATTACK → CHECK HP0 | ต้อง Match ต่อเนื่อง 2 เฟรม");

        while(!_token.IsCancellationRequested)
        {
            if(CornerStop()) { _log("หยุดฉุกเฉิน: เมาส์ชนมุมซ้ายบน");return; }
            if(!IsWindow(hwnd)) { _log("หน้าต่างเกมถูกปิดหรือ HWND ใช้ไม่ได้; หยุด");return; }
            GetWindowThreadProcessId(hwnd, out uint currentPid);
            if(currentPid != (uint)window.ProcessId) { _log("PID ของ HWND เปลี่ยนไปจากหน้าต่างเกมที่เลือก; หยุดเพื่อป้องกันส่งปุ่มผิดหน้าต่าง");return; }

            if(state=="SEARCH" && clock.Elapsed.TotalSeconds-lastTab>=TabInterval)
            {
                _inputProvider.SendSequence(hwnd,_cfg.SendTarget,_cfg.TargetKey,_cfg.KeyDelay,_token,_log);
                lastTab=clock.Elapsed.TotalSeconds;searchHits=0;_targetCount++;
                _status("SEARCH",_attackCount,_targetCount);
            }

            // Once HP100 is confirmed, issue the configured attack sequence immediately.
            // Do not make the attack depend on an additional capture succeeding.
            if(state=="ATTACK")
            {
                _status("ATTACK",_attackCount,_targetCount);
                SendAttackKeys(hwnd);
                _attackCount++;
                hp0Hits=0;
                state="HP0";stateEnteredAt=clock.Elapsed.TotalSeconds;
                lastAttackAt=stateEnteredAt;
                _log($"ส่งชุดโจมตีครั้งที่ {_attackCount} → CHECK HP0; จะโจมตีซ้ำทุก {_cfg.AttackRepeatIntervalSeconds:F2} วินาทีจนยืนยัน HP0; ระหว่างนี้ไม่ส่ง TAB");
                _status("HP0",_attackCount,_targetCount);
                Wait(Math.Max(.03,_cfg.LoopDelay));
                continue;
            }

            Mat? frame=null;
            try
            {
                frame=_captureProvider.Capture(hwnd,_token);
                captureFailures=0;
            }
            catch(OperationCanceledException) when(_token.IsCancellationRequested)
            {
                throw;
            }
            catch(Exception ex)
            {
                searchHits=hp100Hits=hp0Hits=0;
                captureFailures++;
                if(captureFailures==1 || captureFailures%5==0)
                    _log($"Capture error {captureFailures}/{MaxConsecutiveCaptureFailures}: {ex.Message}");
                if(captureFailures>=MaxConsecutiveCaptureFailures)
                {
                    _log("Capture ล้มเหลวต่อเนื่องเกินกำหนด; หยุด Macro เพื่อป้องกันการทำงานต่อโดยไม่มีภาพยืนยัน");
                    return;
                }
                Wait(Math.Max(.05,_cfg.LoopDelay));
                continue;
            }
            using(frame)
            {
                if(frame is null || frame.Empty()) { searchHits=hp100Hits=hp0Hits=0; Wait(Math.Max(.05,_cfg.LoopDelay));continue; }

                if(state=="SEARCH")
                {
                    var m=TemplateMatcher.Match(frame,_cfg.SearchTemplate,_cfg.Threshold);
                    searchHits=m.Matched?searchHits+1:0;
                    if(clock.Elapsed.TotalSeconds-lastTelemetry>=0.25)
                    {
                        _telemetry?.Invoke(new VisionTelemetry(state,"SEARCH",m.Score,m.Matched,searchHits,RequiredHits,frame.Width,frame.Height,DateTime.Now));
                        lastTelemetry=clock.Elapsed.TotalSeconds;
                    }
                    if(searchHits>=RequiredHits)
                    {
                        state="HP100";hp100Hits=0;stateEnteredAt=clock.Elapsed.TotalSeconds;
                        _log($"ยืนยันพบมอนสเตอร์ score={m.Score:F3} → CHECK HP100");
                        _status("HP100",_attackCount,_targetCount);
                    }
                }
                else if(state=="HP100")
                {
                    if(clock.Elapsed.TotalSeconds-stateEnteredAt>=Hp100TimeoutSeconds)
                    {
                        _log($"ไม่พบ HP100 ภายใน {Hp100TimeoutSeconds:F0} วินาที; กลับ SEARCH โดยไม่โจมตี");
                        state="SEARCH";searchHits=hp100Hits=0;lastTab=clock.Elapsed.TotalSeconds;
                        _status("SEARCH",_attackCount,_targetCount);
                        Wait(Math.Max(.03,_cfg.LoopDelay));
                        continue;
                    }
                    var m=TemplateMatcher.Match(frame,_cfg.Hp100Template,_cfg.Threshold);
                    hp100Hits=m.Matched?hp100Hits+1:0;
                    if(clock.Elapsed.TotalSeconds-lastTelemetry>=0.25)
                    {
                        _telemetry?.Invoke(new VisionTelemetry(state,"HP100",m.Score,m.Matched,hp100Hits,RequiredHits,frame.Width,frame.Height,DateTime.Now));
                        lastTelemetry=clock.Elapsed.TotalSeconds;
                    }
                    if(hp100Hits>=RequiredHits)
                    {
                        _log($"ยืนยัน HP100 score={m.Score:F3} → ATTACK");
                        state="ATTACK";
                    }
                }
                else if(state=="HP0")
                {

                    var m=TemplateMatcher.Match(frame,_cfg.Hp0Template,_cfg.Threshold);
                    hp0Hits=m.Matched?hp0Hits+1:0;
                    if(clock.Elapsed.TotalSeconds-lastTelemetry>=0.25)
                    {
                        _telemetry?.Invoke(new VisionTelemetry(state,"HP0",m.Score,m.Matched,hp0Hits,RequiredHits,frame.Width,frame.Height,DateTime.Now));
                        lastTelemetry=clock.Elapsed.TotalSeconds;
                    }
                    if(hp0Hits>=RequiredHits)
                    {
                        _log($"ยืนยัน HP0 score={m.Score:F3} → อนุญาตให้ SEARCH เป้าหมายใหม่");
                        CountConfirmedHp0(hwnd);
                        state="SEARCH";searchHits=hp100Hits=hp0Hits=0;lastTab=-TabInterval;stateEnteredAt=clock.Elapsed.TotalSeconds;
                        _status("SEARCH",_attackCount,_targetCount);
                    }
                    else if(clock.Elapsed.TotalSeconds-report>=3)
                    {
                        _log($"CHECK HP0 score={m.Score:F3} match={m.Matched} ต่อเนื่อง={hp0Hits}/{RequiredHits}; ยังไม่ค้นหาใหม่");
                        report=clock.Elapsed.TotalSeconds;
                    }

                    // Repeat the configured attack sequence while the current target is not confirmed dead.
                    // HP0 confirmation is evaluated first, so no extra attack is sent after the 2-hit confirmation.
                    if(hp0Hits<RequiredHits && clock.Elapsed.TotalSeconds-lastAttackAt>=_cfg.AttackRepeatIntervalSeconds)
                    {
                        _inputProvider.SendSequence(hwnd,_cfg.SendTarget,_cfg.AttackKey,_cfg.KeyDelay,_token,_log);
                        _attackCount++;
                        lastAttackAt=clock.Elapsed.TotalSeconds;
                        _log($"ยังไม่ยืนยัน HP0; ส่งชุดโจมตีซ้ำครั้งที่ {_attackCount} (ช่วง {_cfg.AttackRepeatIntervalSeconds:F2} วินาที)");
                        _status("HP0",_attackCount,_targetCount);
                    }
                }
            }
            if(clock.Elapsed.TotalSeconds-report>=5)
            {
                _log($"สถานะ {state} | โจมตี {_attackCount} | ค้นหาเป้า {_targetCount}");
                report=clock.Elapsed.TotalSeconds;
            }
            Wait(Math.Max(.03,_cfg.LoopDelay));
        }
        _log("Worker หยุดตามคำสั่ง");
    }
}
