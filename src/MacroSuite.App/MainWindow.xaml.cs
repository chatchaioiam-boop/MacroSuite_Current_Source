using System.Globalization;
using System.IO;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using MacroSuite.App.Services;
using MacroSuite.Capture.Abstractions;
using MacroSuite.Contracts;
using MacroSuite.Diagnostics;
using MacroSuite.FrameGrab;
using MacroSuite.InputTesting;
using DMO.VisualMacro.Models;
using DMO.VisualMacro.Services;

namespace DMO.VisualMacro;

public partial class MainWindow : Window
{
    readonly CaptureOrchestrator _capture = new();
    CancellationTokenSource? _captureCts;
    SharedFrameProducer? _frameProducer;
    CancellationTokenSource? _macroCts;
    Task? _macroTask;
    SharedFrameReader? _frameReader;
    CancellationTokenSource? _readerCts;
    Task? _readerTask;
    GameWindowInfo? _selectedWindow;
    readonly SemaphoreSlim _commands = new(1, 1);
    bool _shutdownStarted;
    bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
        _capture.StatusChanged += (_, message) => Send("log", message);
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await Web.EnsureCoreWebView2Async();
            Web.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            Web.CoreWebView2.NavigateToString(DashboardHtml);
            LoadingOverlay.Visibility = Visibility.Collapsed;
            Send("status", "MacroSuite ready");
            RefreshWindows();
        }
        catch (Exception ex)
        {
            MessageBox.Show("WebView2 เริ่มต้นไม่สำเร็จ: " + ex.Message,
                "MacroSuite", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            _ = HandleCommandAsync(doc.RootElement.Clone());
        }
        catch (Exception ex) { Send("error", ex.Message); }
    }

    async Task HandleCommandAsync(JsonElement root)
    {
        await _commands.WaitAsync();
        try
        {
            string command = ReadString(root, "command");
            switch (command)
            {
                case "refreshWindows":
                    RefreshWindows();
                    break;
                case "selectWindow":
                    SelectWindow(ReadString(root, "hwnd"));
                    break;
                case "diagnostics":
                    await RunDiagnosticsAsync();
                    break;
                case "startCapture":
                    await StartCaptureAsync(root);
                    break;
                case "stopCapture":
                    await StopCaptureAsync();
                    break;
                case "startMacro":
                    StartMacro(root);
                    break;
                case "stopMacro":
                    await StopMacroAsync();
                    break;
                case "inputTest":
                    await RunInputTestAsync();
                    break;
                case "connectFrameReader":
                    await ConnectFrameReaderAsync(ReadString(root, "name"));
                    break;
                case "disconnectFrameReader":
                    await DisconnectFrameReaderAsync();
                    break;
                case "hookStatus":
                    ShowHookReadiness();
                    break;
                default:
                    Send("error", "Unknown command: " + command);
                    break;
            }
        }
        catch (OperationCanceledException) { Send("status", "Operation cancelled"); }
        catch (Exception ex) { Send("error", ex.Message); }
        finally { _commands.Release(); }
    }

    void RefreshWindows()
    {
        nint own = new WindowInteropHelper(this).Handle;
        var windows = WindowFinder.EnumerateTopLevel()
            .Where(x => x.Handle != own)
            .Select(x => new
            {
                hwnd = "0x" + x.Handle.ToInt64().ToString("X"),
                x.Title, x.ClassName, x.ProcessId, x.Executable, x.Width, x.Height
            }).ToArray();
        Send("windows", windows);
        Send("log", $"พบหน้าต่างที่มองเห็นได้ {windows.Length} รายการ");
    }

    void SelectWindow(string hwndText)
    {
        string hex = hwndText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hwndText[2..] : hwndText;
        if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long value))
            throw new ArgumentException("HWND ไม่ถูกต้อง");

        _selectedWindow = WindowFinder.EnumerateTopLevel()
            .FirstOrDefault(x => x.Handle.ToInt64() == value);
        if (_selectedWindow is null) throw new InvalidOperationException("ไม่พบหน้าต่างเป้าหมายแล้ว กรุณากด Refresh");
        Send("selected", new
        {
            hwnd = "0x" + _selectedWindow.Handle.ToInt64().ToString("X"),
            _selectedWindow.Title, _selectedWindow.ClassName, _selectedWindow.ProcessId,
            _selectedWindow.Executable, _selectedWindow.Width, _selectedWindow.Height
        });
        Send("status", "เลือกหน้าต่าง " + _selectedWindow.Title);
    }

    GameWindowInfo RequireSelected() =>
        _selectedWindow ?? throw new InvalidOperationException("กรุณาเลือกหน้าต่างเกมก่อน");

    async Task RunDiagnosticsAsync()
    {
        var window = RequireSelected();
        var report = await DiagGate.Default.EvaluateAsync(window.Handle);
        Send("diagnostics", new
        {
            verdict = report.Verdict.ToString(),
            wgcCandidate = report.WgcAllowed,
            findings = report.Findings
        });
    }

    async Task StartCaptureAsync(JsonElement root)
    {
        var window = RequireSelected();
        if (_capture.ActiveBackend is not null)
            throw new InvalidOperationException("หยุด Capture test ก่อนเริ่ม Macro เพื่อไม่ให้เปิด capture ซ้ำ");
        if (_macroTask is { IsCompleted: false })
            throw new InvalidOperationException("หยุด Macro ก่อนเริ่ม Capture test เพื่อไม่ให้เปิด capture ซ้ำ");
        await StopCaptureAsync();

        int fps = ReadInt(root, "fps", 30);
        string sharedName = ReadString(root, "producerName");
        _captureCts = new CancellationTokenSource();

        var counter = new FrameCounterSink(count => Send("frames", count));
        ICaptureSink sink = counter;
        if (!string.IsNullOrWhiteSpace(sharedName))
        {
            int width = Math.Max(1, window.Width);
            int height = Math.Max(1, window.Height);
            _frameProducer = new SharedFrameProducer(sharedName, width, height, checked(width * 4));
            sink = new CompositeSink(counter, _frameProducer);
            Send("log", "Shared Memory Producer: " + sharedName);
        }

        await _capture.StartAsync(window.Handle, fps, sink, _captureCts.Token);
        Send("status", "Capture started — " + _capture.ActiveBackend);
    }

    async Task StopCaptureAsync()
    {
        _captureCts?.Cancel();
        try { await _capture.StopAsync(); }
        finally
        {
            _captureCts?.Dispose();
            _captureCts = null;
            _frameProducer?.Dispose();
            _frameProducer = null;
        }
        Send("status", "Capture stopped");
    }

    void StartMacro(JsonElement root)
    {
        var window = RequireSelected();
        if (_capture.ActiveBackend is not null || _captureCts is not null)
            throw new InvalidOperationException("หยุด Capture test ก่อนเริ่ม Macro เพื่อไม่ให้เปิด capture ซ้ำ");
        if (_macroTask is { IsCompleted: false })
            throw new InvalidOperationException("Macro กำลังทำงานอยู่");

        string search = ReadString(root, "searchTemplate");
        string hp100 = ReadString(root, "hp100Template");
        string hp0 = ReadString(root, "hp0Template");
        if (!File.Exists(search) || !File.Exists(hp100) || !File.Exists(hp0))
            throw new FileNotFoundException("กรุณาระบุไฟล์ Search, HP100 และ HP0 Template ให้ครบ");

        _macroCts?.Dispose();
        _macroCts = new CancellationTokenSource();
        string inputProvider = ReadString(root, "inputProvider", "window-message");
        if (inputProvider.Equals("directinput-hook", StringComparison.OrdinalIgnoreCase))
        {
            string helper = Path.Combine(AppContext.BaseDirectory, "hooks", "MacroSuite.DmoHook.Helper.exe");
            string hookDll = Path.Combine(AppContext.BaseDirectory, "hooks", "DmoHookPipe.dll");
            if (!File.Exists(helper) || !File.Exists(hookDll))
                throw new FileNotFoundException("DirectInput Hook ต้องมีทั้ง MacroSuite.DmoHook.Helper.exe และ DmoHookPipe.dll ในโฟลเดอร์ hooks");
        }

        var config = new AppConfig
        {
            WindowTitle = window.Title.StartsWith("Client Version", StringComparison.OrdinalIgnoreCase) ? "Client Version" : window.Title,
            WindowClass = window.ClassName,
            WindowPid = window.ProcessId,
            WindowExe = window.Executable,
            SearchTemplate = search,
            Hp100Template = hp100,
            Hp0Template = hp0,
            TargetKey = ReadString(root, "targetKey", "TAB"),
            AttackKey = ReadString(root, "attackKey", "1"),
            Threshold = ReadDouble(root, "threshold", 0.80),
            LoopDelay = ReadDouble(root, "loopDelay", 0.12),
            SendTarget = "fallback",
            InputProvider = inputProvider
        };

        var worker = new MacroWorker(config, _macroCts.Token,
            message => Send("log", message),
            (state, attack, target) => Send("macroStatus", new { state, attack, target }),
            telemetry => Send("telemetry", telemetry.ToString() ?? ""));
        _macroTask = worker.RunAsync();
        _ = ObserveMacroAsync(_macroTask);
        Send("status", "Macro started — capture uses MacroSuite CaptureOrchestrator");
    }

    async Task ObserveMacroAsync(Task task)
    {
        try { await task; Send("status", "Macro finished"); }
        catch (OperationCanceledException) { Send("status", "Macro stopped"); }
        catch (Exception ex) { Send("error", "Macro: " + ex.Message); }
    }

    async Task StopMacroAsync()
    {
        _macroCts?.Cancel();
        try
        {
            if (_macroTask is not null) await _macroTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Send("error", "Macro stopped with error: " + ex.Message); }
        finally
        {
            _macroTask = null;
            _macroCts?.Dispose();
            _macroCts = null;
        }
        Send("status", "Macro stopped");
    }

    void ShowHookReadiness()
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "hooks", "MacroSuite.DmoHook.Helper.exe");
        string dll = Path.Combine(AppContext.BaseDirectory, "hooks", "DmoHookPipe.dll");
        bool ready = File.Exists(helper) && File.Exists(dll);
        Send("status", ready
            ? "x86 DMO Hook artifacts present. Select DirectInput Hook in Macro Controller; runtime injection and key delivery will be checked on first use."
            : $"x86 DMO Hook not packaged. helper={File.Exists(helper)}, dll={File.Exists(dll)}");
    }

    async Task RunInputTestAsync()
    {
        var window = RequireSelected();
        var results = await new ForegroundInputTest().RunAsync(window.Handle, CancellationToken.None);
        Send("inputResults", results);
    }

    async Task ConnectFrameReaderAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("กรุณาระบุ Shared Memory name");
        await DisconnectFrameReaderAsync();
        _frameReader = new SharedFrameReader(name);
        _readerCts = new CancellationTokenSource();
        var reader = _frameReader;
        var token = _readerCts.Token;
        _readerTask = Task.Run(() => ReaderLoopAsync(reader, token), token);
        Send("status", "FrameGrab Reader connected: " + name);
    }

    async Task ReaderLoopAsync(SharedFrameReader reader, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (reader.TryRead(out _, out var header))
                    Send("frameRead", new { header.ProducerSeq, header.Width, header.Height, header.Stride });
                await Task.Delay(100, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Send("error", "FrameGrab Reader: " + ex.Message); }
    }

    async Task DisconnectFrameReaderAsync()
    {
        _readerCts?.Cancel();
        if (_readerTask is not null)
        {
            try { await _readerTask; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Send("error", "FrameGrab Reader stopped: " + ex.Message); }
        }
        _readerTask = null;
        _readerCts?.Dispose();
        _readerCts = null;
        _frameReader?.Dispose();
        _frameReader = null;
    }

    void Send(string type, object? data)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => Send(type, data)));
            return;
        }
        try
        {
            if (Web.CoreWebView2 is null) return;
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, data }, JsonOptions));
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    static string ReadString(JsonElement root, string name, string fallback = "")
    {
        return root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback : fallback;
    }

    static int ReadInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt32(out int result) ? result : fallback;

    static double ReadDouble(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var value) && value.TryGetDouble(out double result) ? result : fallback;

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true;

        try { await StopMacroAsync(); } catch { }
        try { await StopCaptureAsync(); } catch { }
        try { await DisconnectFrameReaderAsync(); } catch { }
        try { await _capture.DisposeAsync(); } catch { }
        _allowClose = true;
        Close();
    }

    sealed class FrameCounterSink : ICaptureSink
    {
        readonly Action<long> _report;
        long _frames;
        public FrameCounterSink(Action<long> report) => _report = report;
        public void OnFrame(in FrameView frame)
        {
            long count = Interlocked.Increment(ref _frames);
            if (count % 30 == 0) _report(count);
        }
    }

    const string DashboardHtml = """
<!doctype html>
<html lang="th"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>MacroSuite</title>
<style>
:root{color-scheme:dark;font-family:Segoe UI,Arial;background:#08111f;color:#e8f0fa}
body{margin:0;padding:22px}h1{margin:0 0 6px;font-size:25px}small,.muted{color:#93a7bf}
.layout{display:grid;grid-template-columns:1fr 1fr;gap:14px;margin-top:18px}
section{background:#111e30;border:1px solid #263850;border-radius:12px;padding:16px;min-width:0}
h2{font-size:16px;margin:0 0 12px;color:#b9d4f2}
button{background:#1d4d77;color:white;border:0;border-radius:7px;padding:9px 12px;margin:4px;cursor:pointer}
button.secondary{background:#33445b}button.warn{background:#7b3e36}
input,select{background:#091625;color:#e8f0fa;border:1px solid #344a64;border-radius:6px;padding:8px;width:100%;box-sizing:border-box;margin:4px 0 8px}
.row{display:flex;gap:8px;align-items:center}.row>*{flex:1}.status{padding:10px;background:#0a1929;border-radius:7px;margin-top:8px;color:#9fd3ff}
pre{white-space:pre-wrap;overflow:auto;max-height:240px;background:#07111d;padding:10px;border-radius:8px;font-size:12px}
.full{grid-column:1/-1}.hint{font-size:12px;color:#93a7bf;line-height:1.5}
</style></head><body>
<h1>MacroSuite</h1><small>WPF Main Controller · WGC → GDI fallback · Diagnostics · MacroWorker · FrameGrab · Input Test</small>
<div class="status" id="status">กำลังเชื่อมต่อ Main WPF...</div>
<div class="layout">
<section><h2>1. Target Window</h2><button onclick="send('refreshWindows')">Refresh Windows</button>
<select id="windows"><option value="">เลือกหน้าต่างเกม</option></select><button onclick="send('selectWindow',{hwnd:val('windows')})">Select Target</button>
<div id="selected" class="hint">ยังไม่ได้เลือกหน้าต่าง</div><button class="secondary" onclick="send('diagnostics')">Run DmoDiag + DwmCap</button><pre id="diagnostics">ยังไม่มีผล Diagnostics</pre></section>
<section><h2>2. Background Capture</h2><label class="hint">FPS</label><input id="fps" type="number" value="30" min="1" max="120">
<label class="hint">Shared Memory Producer name (เว้นว่างถ้าไม่ใช้)</label><input id="producer" placeholder="MacroSuite.FrameGrab.1234">
<div class="row"><button onclick="send('startCapture',{fps:+val('fps'),producerName:val('producer')})">Start Capture</button><button class="warn" onclick="send('stopCapture')">Stop Capture</button></div>
<div id="frames" class="hint">Frames: 0</div></section>
<section><h2>3. Macro Controller</h2><label class="hint">Input Provider</label>
<select id="inputProvider"><option value="window-message">Window Message (default)</option><option value="directinput-hook">DirectInput Hook · x86 helper for DMO</option><option value="post-message">PostMessage (experimental)</option></select>
<label class="hint">Search / HP100 / HP0 templates</label>
<input id="search" placeholder="Search template path"><input id="hp100" placeholder="HP100 template path"><input id="hp0" placeholder="HP0 template path">
<div class="row"><input id="attack" value="1" placeholder="Attack key"><input id="target" value="TAB" placeholder="Target key"></div>
<div class="row"><input id="threshold" type="number" value="0.80" step="0.01"><input id="delay" type="number" value="0.12" step="0.01"></div>
<div class="row"><button onclick="send('startMacro',{searchTemplate:val('search'),hp100Template:val('hp100'),hp0Template:val('hp0'),attackKey:val('attack'),targetKey:val('target'),threshold:+val('threshold'),loopDelay:+val('delay'),inputProvider:val('inputProvider')})">Start Macro</button><button class="warn" onclick="send('stopMacro')">Stop Macro</button></div>
<div id="macro" class="hint">Macro not running</div></section>
<section><h2>4. FrameGrab Reader</h2><label class="hint">Connect to an existing compatible Shared Memory Producer</label>
<input id="reader" placeholder="Shared Memory name">
<div class="row"><button onclick="send('connectFrameReader',{name:val('reader')})">Connect Reader</button><button class="secondary" onclick="send('disconnectFrameReader')">Disconnect</button></div>
<div id="readerStatus" class="hint">Reader disconnected</div></section>
<section><h2>5. Input Testing</h2><p class="hint">ทดสอบ PostMessage / SendMessage / SendInput; เส้นทาง SendInput อาจย้าย cursor และเปลี่ยน foreground ชั่วคราว</p>
<button onclick="if(confirm('อนุญาตให้ทดสอบ input กับหน้าต่างเป้าหมายหรือไม่?'))send('inputTest')">Run ForegroundInputTest</button>
<pre id="inputResults">ยังไม่มีผล Input Test</pre></section>
<section><h2>6. Injector / Hook</h2><p class="hint">DMO x86 ใช้ DmoHookPipe.dll ผ่าน helper x86 แยก process; Main WPF ยังคงเป็น controller หลัก</p>
<button class="secondary" onclick="send('hookStatus')">Show Hook Readiness</button></section>
<section class="full"><h2>System Log</h2><pre id="log"></pre></section>
</div>
<script>
const val=id=>document.getElementById(id).value;
const send=(command,data={})=>window.chrome.webview.postMessage({command,...data});
window.chrome.webview.addEventListener('message',e=>{
 const m=e.data,d=m.data;
 if(m.type==='status')document.getElementById('status').textContent=d;
 if(m.type==='error')log('ERROR: '+d);
 if(m.type==='log')log(d);
 if(m.type==='windows'){const s=document.getElementById('windows');s.innerHTML='<option value="">เลือกหน้าต่างเกม</option>';d.forEach(w=>{const o=document.createElement('option');o.value=w.hwnd;o.textContent=w.title+' | '+w.executable+' | PID '+w.processId;s.appendChild(o);});}
 if(m.type==='selected')document.getElementById('selected').textContent=d.title+' | '+d.className+' | PID '+d.processId+' | '+d.hwnd;
 if(m.type==='diagnostics')document.getElementById('diagnostics').textContent=JSON.stringify(d,null,2);
 if(m.type==='frames')document.getElementById('frames').textContent='Frames received: '+d;
 if(m.type==='macroStatus')document.getElementById('macro').textContent=JSON.stringify(d);
 if(m.type==='telemetry')log('Telemetry: '+d);
 if(m.type==='inputResults')document.getElementById('inputResults').textContent=JSON.stringify(d,null,2);
 if(m.type==='frameRead')document.getElementById('readerStatus').textContent='Seq '+d.producerSeq+' · '+d.width+'x'+d.height+' · stride '+d.stride;
});
function log(s){const p=document.getElementById('log');p.textContent+=String(s)+'\n';p.scrollTop=p.scrollHeight;}
</script></body></html>
""";
}