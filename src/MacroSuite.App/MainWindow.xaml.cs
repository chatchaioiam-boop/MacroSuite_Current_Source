using System.Globalization;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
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
    PreviewSink? _previewSink;
    SharedFrameProducer? _frameProducer;
    CancellationTokenSource? _macroCts;
    Task? _macroTask;
    SharedFrameReader? _frameReader;
    PreviewSink? _readerPreviewSink;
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
            if (_shutdownStarted) return;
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
                case "browseTemplate":
                    BrowseTemplate(ReadString(root, "templateId"));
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
            gdiCandidate = report.GdiAllowed,
            findings = report.Findings
        });
    }

    async Task StartCaptureAsync(JsonElement root)
    {
        var window = RequireSelected();
        if (_frameReader is not null)
            throw new InvalidOperationException("Disconnect FrameGrab Reader ก่อนเริ่ม Local Capture");
        if (_capture.ActiveBackend is not null)
            throw new InvalidOperationException("หยุด Capture test ก่อนเริ่ม Macro เพื่อไม่ให้เปิด capture ซ้ำ");
        if (_macroTask is { IsCompleted: false })
            throw new InvalidOperationException("หยุด Macro ก่อนเริ่ม Capture test เพื่อไม่ให้เปิด capture ซ้ำ");
        await StopCaptureAsync();

        int fps = ReadInt(root, "fps", 30);
        string sharedName = ReadString(root, "producerName");
        _captureCts = new CancellationTokenSource();

        _previewSink = new PreviewSink(
            frame => SendAsync("previewFrame", frame),
            message => Send("previewError", message),
            () => _capture.ActiveBackend?.ToString() ?? "Starting");
        ICaptureSink sink = _previewSink;
        try
        {
            if (!string.IsNullOrWhiteSpace(sharedName))
            {
                int width = Math.Max(1, window.Width);
                int height = Math.Max(1, window.Height);
                _frameProducer = new SharedFrameProducer(sharedName, width, height, checked(width * 4));
                sink = new CompositeSink(message => Send("log", message), _previewSink, _frameProducer);
                Send("log", "Shared Memory Producer: " + sharedName);
            }

            await _capture.StartAsync(window.Handle, fps, sink, _captureCts.Token);
            Send("captureState", new { running = true, backend = _capture.ActiveBackend?.ToString() });
            Send("status", "Capture started — " + _capture.ActiveBackend);
        }
        catch
        {
            if (_previewSink is not null) await _previewSink.DisposeAsync();
            _previewSink = null;
            _frameProducer?.Dispose();
            _frameProducer = null;
            _captureCts?.Dispose();
            _captureCts = null;
            throw;
        }
    }

    async Task StopCaptureAsync()
    {
        _captureCts?.Cancel();
        try { await _capture.StopAsync(); }
        finally
        {
            if (_previewSink is not null) await _previewSink.DisposeAsync();
            _previewSink = null;
            _captureCts?.Dispose();
            _captureCts = null;
            _frameProducer?.Dispose();
            _frameProducer = null;
        }
        Send("captureState", new { running = false, backend = "Stopped" });
        Send("status", "Capture stopped");
    }

    void BrowseTemplate(string templateId)
    {
        string label = templateId switch
        {
            "search" => "Search Template",
            "hp100" => "HP100 Template",
            "hp0" => "HP0 Template",
            _ => throw new ArgumentException("Template field ไม่ถูกต้อง")
        };
        var dialog = new OpenFileDialog
        {
            Title = "เลือก " + label,
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            Send("templateSelected", new { templateId, path = dialog.FileName });
            Send("status", "เลือก " + label + " แล้ว");
        }
    }

    void StartMacro(JsonElement root)
    {
        var window = RequireSelected();
        if (_frameReader is not null)
            throw new InvalidOperationException("Disconnect FrameGrab Reader ก่อนเริ่ม Macro Controller");
        if (_capture.ActiveBackend is not null || _captureCts is not null)
            throw new InvalidOperationException("หยุด Capture test ก่อนเริ่ม Macro เพื่อไม่ให้เปิด capture ซ้ำ");
        if (_macroTask is { IsCompleted: false })
            throw new InvalidOperationException("Macro กำลังทำงานอยู่");

        string search = ReadString(root, "searchTemplate");
        string hp100 = ReadString(root, "hp100Template");
        string hp0 = ReadString(root, "hp0Template");
        if (!File.Exists(search) || !File.Exists(hp100) || !File.Exists(hp0))
            throw new FileNotFoundException("กรุณาระบุไฟล์ Search, HP100 และ HP0 Template ให้ครบ");

        string inputProvider = "directinput-hook";
        if (inputProvider.Equals("directinput-hook", StringComparison.OrdinalIgnoreCase))
        {
            string helper = Path.Combine(AppContext.BaseDirectory, "hooks", "MacroSuite.DmoHook.Helper.exe");
            string hookDll = Path.Combine(AppContext.BaseDirectory, "hooks", "DmoHookPipe.dll");
            if (!File.Exists(helper) || !File.Exists(hookDll))
                throw new FileNotFoundException("DirectInput Hook ต้องมีทั้ง MacroSuite.DmoHook.Helper.exe และ DmoHookPipe.dll ในโฟลเดอร์ hooks");
        }

        string[] attackKeys = ReadStringArray(root, "attackKeys");
        if (attackKeys.Length == 0)
            throw new InvalidOperationException("กรุณาเลือกปุ่มโจมตีอย่างน้อย 1 ปุ่ม");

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
            AttackKey = attackKeys[0],
            AttackKeys = attackKeys,
            CounterEnabled = ReadBool(root, "counterEnabled"),
            CounterTarget = Math.Clamp(ReadInt(root, "counterTarget", 10), 1, 9999),
            Threshold = ReadDouble(root, "threshold", 0.80),
            LoopDelay = ReadDouble(root, "loopDelay", 0.12),
            SendTarget = "fallback",
            InputProvider = inputProvider
        };

        _macroCts?.Dispose();
        _macroCts = new CancellationTokenSource();

        var captureAdapter = new MacroSuiteCaptureProviderAdapter(_capture, message => Send("log", message));
        var worker = new MacroWorker(config, _macroCts.Token,
            message => Send("log", message),
            (state, attack, target) => Send("macroStatus", new { state, attack, target }),
            telemetry => Send("telemetry", telemetry.ToString() ?? ""),
            captureProvider: captureAdapter,
            counterStatus: (current, total) => Send("counterStatus", new { current, total }));
        _macroTask = worker.RunAsync();
        _ = ObserveMacroAsync(_macroTask);
        Send("status", "Macro starting — DirectInput Hook only; input remains unverified until the x86 helper completes injection and pipe handshake");
    }

    async Task ObserveMacroAsync(Task task)
    {
        try { await task; Send("status", "Macro finished"); }
        catch (OperationCanceledException) { Send("status", "Macro stopped"); }
        catch (Exception ex) { Send("error", "Macro: " + ex.Message); }
        finally
        {
            // A completed run must release its session state; do not clear a newer run.
            if (ReferenceEquals(_macroTask, task))
            {
                _macroTask = null;
                _macroCts?.Dispose();
                _macroCts = null;
            }
        }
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
        bool helperExists = File.Exists(helper);
        bool dllExists = File.Exists(dll);
        bool ready = helperExists && dllExists;

        var result = new
        {
            ready,
            helperExists,
            dllExists,
            helperPath = helper,
            dllPath = dll,
            message = ready
                ? "พบไฟล์ x86 Helper และ Hook DLL ครบแล้ว แต่ยังไม่ได้ยืนยันการ Inject หรือการรับ Key ในเกมจริง"
                : "ไฟล์ Hook ยังไม่ครบ ตรวจสอบรายละเอียดด้านล่าง"
        };

        Send("hookReadiness", result);
        Send("status", ready ? "Hook package readiness: READY (runtime not yet verified)" : "Hook package readiness: INCOMPLETE");
        Send("log", $"Hook readiness: helper={helperExists}; dll={dllExists}; runtime injection not tested");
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
        if (_capture.ActiveBackend is not null || _macroTask is { IsCompleted: false })
            throw new InvalidOperationException("หยุด Local Capture หรือ Macro ก่อนเชื่อม FrameGrab Reader");
        await DisconnectFrameReaderAsync();

        _frameReader = new SharedFrameReader(name);
        _readerPreviewSink = new PreviewSink(
            frame => SendAsync("previewFrame", frame),
            message => Send("previewError", message),
            () => "SharedMemory");
        _readerCts = new CancellationTokenSource();
        var reader = _frameReader;
        var preview = _readerPreviewSink;
        var token = _readerCts.Token;
        _readerTask = Task.Run(() => ReaderLoopAsync(reader, preview, token), token);
        Send("captureState", new { running = true, backend = "SharedMemory" });
        Send("readerStatus", "Connected — waiting for Shared Memory frames");
        Send("status", "FrameGrab Reader connected — received frames appear in Live Capture Preview: " + name);
    }

    async Task ReaderLoopAsync(SharedFrameReader reader, PreviewSink preview, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (reader.TryRead(out var pixels, out var header))
                {
                    var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                    try
                    {
                        var frame = new FrameView(pin.AddrOfPinnedObject(), header.Width, header.Height,
                            header.Stride, header.TimestampTicks, header.ProducerSeq);
                        preview.OnFrame(in frame);
                    }
                    finally { pin.Free(); }

                    Send("frameRead", new { header.ProducerSeq, header.Width, header.Height, header.Stride });
                }
                await Task.Delay(33, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Send("error", "FrameGrab Reader: " + ex.Message);
            Send("readerStatus", "Reader error: " + ex.Message);
            Send("captureState", new { running = false, backend = "SharedMemory error" });
        }
    }

    async Task DisconnectFrameReaderAsync()
    {
        bool wasConnected = _frameReader is not null || _readerPreviewSink is not null;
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
        if (_readerPreviewSink is not null) await _readerPreviewSink.DisposeAsync();
        _readerPreviewSink = null;
        if (wasConnected)
        {
            Send("captureState", new { running = false, backend = "Stopped" });
            Send("readerStatus", "Reader disconnected");
            Send("status", "FrameGrab Reader disconnected");
        }
    }

    Task SendAsync(string type, object? data)
    {
        if (Dispatcher.CheckAccess())
        {
            Send(type, data);
            return Task.CompletedTask;
        }
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return Task.CompletedTask;
        try
        {
            return Dispatcher.InvokeAsync(
                () => Send(type, data),
                System.Windows.Threading.DispatcherPriority.Background).Task;
        }
        catch (InvalidOperationException)
        {
            return Task.CompletedTask;
        }
    }

    void Send(string type, object? data)
    {
        if (_shutdownStarted || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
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

    static bool ReadBool(JsonElement root, string name, bool fallback = false) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : fallback;

    static string[] ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var keys = new List<string>();
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                keys.Add(item.GetString()!);
        return keys.ToArray();
    }

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true;

        // Let any command already in progress finish before tearing down shared services.
        await _commands.WaitAsync();
        try
        {
            try { await StopMacroAsync(); } catch { }
            try { await StopCaptureAsync(); } catch { }
            try { await DisconnectFrameReaderAsync(); } catch { }
            try { await _capture.DisposeAsync(); } catch { }
        }
        finally
        {
            _commands.Release();
        }

        // Defer the final Close until this Closing event has fully unwound.
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(() =>
                {
                    _allowClose = true;
                    Close();
                }));
        }
    }

    const string DashboardHtml = """
<!doctype html>
<html lang="th"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>MacroSuite</title>
<style>
:root{color-scheme:dark;font-family:"Segoe UI",Tahoma,sans-serif;background:#070d18;color:#e8f1ff;--panel:#101b2c;--panel2:#142238;--line:#223650;--muted:#8da5c2;--teal:#42dfc1;--blue:#65a9ff;--danger:#ff7e83}
*{box-sizing:border-box}body{margin:0;min-height:100vh;background:radial-gradient(ellipse at 72% -12%,#153b58 0,transparent 40%),#070d18}
button,input,select{font:inherit}button{border:1px solid transparent;background:linear-gradient(135deg,#167e83,#1766a1);color:#f4ffff;border-radius:9px;padding:10px 15px;cursor:pointer;font-weight:600;transition:.18s}
button:hover{filter:brightness(1.16);transform:translateY(-1px)}button.secondary{background:#1b2b42;border-color:#304660;color:#dceaff}button.warn{background:#512b38;border-color:#77404a;color:#ffdce0}
input,select{background:#091525;color:#e7f1ff;border:1px solid #2b405b;border-radius:8px;padding:10px 11px;width:100%;margin:5px 0 10px;outline:none}
input:focus,select:focus{border-color:#42cdbd;box-shadow:0 0 0 3px #42cdbd20}label,.hint{font-size:12px;color:var(--muted);line-height:1.6}.file-row{display:flex;gap:8px;align-items:center}.file-row input{flex:1;min-width:0}.file-row button{white-space:nowrap;padding:9px 13px;margin:5px 0 10px}.subpanel{margin-top:14px;background:#0c1727}.subpanel h3{margin:0 0 8px;font-size:14px}.check-grid{display:grid;grid-template-columns:repeat(4,minmax(70px,1fr));gap:8px}.check{display:flex;align-items:center;gap:8px;padding:8px 10px;background:#13243a;border:1px solid #29415e;border-radius:8px;color:#dceaff;font-size:13px}.check input{width:auto;margin:0;accent-color:#42dfc1}.counter-config{display:flex;align-items:end;gap:24px;flex-wrap:wrap}.counter-config>div{width:180px}.counter-config input[type=number]{margin-bottom:0}
.app{display:grid;grid-template-columns:236px minmax(0,1fr);min-height:100vh}.sidebar{border-right:1px solid #1d3048;background:#091321ee;padding:24px 16px;display:flex;flex-direction:column;gap:28px}
.brand{display:flex;align-items:center;gap:11px;padding:0 9px}.brand-mark{width:38px;height:38px;border-radius:12px;background:linear-gradient(145deg,#42dfc1,#2477b8);display:grid;place-items:center;color:#071622;font-size:20px;font-weight:900;box-shadow:0 8px 24px #28cdb533}
.brand strong{font-size:16px;letter-spacing:1.2px}.brand small{display:block;color:#7893b2;font-size:10px;letter-spacing:1.7px;margin-top:3px}
.nav-label{font-size:10px;color:#617b99;letter-spacing:1.8px;padding:0 12px;margin-bottom:8px}.nav{display:grid;gap:6px}.nav button{display:flex;align-items:center;gap:12px;text-align:left;background:transparent;border:1px solid transparent;color:#91a7c1;padding:12px;border-radius:9px;font-weight:500}.nav button .ico{width:20px;text-align:center;color:#6f93b8}.nav button.active{background:linear-gradient(90deg,#15384a,#10243a);border-color:#24566a;color:#eafffb}.nav button.active .ico{color:var(--teal)}
.sidebar-foot{margin-top:auto;padding:14px;border:1px solid #1e354c;border-radius:12px;background:#0d1a2a}.live-dot{display:inline-block;width:7px;height:7px;border-radius:50%;background:var(--teal);box-shadow:0 0 12px #42dfc1;margin-right:7px}
main{min-width:0;padding:28px clamp(18px,3vw,42px) 40px}.topbar{display:flex;align-items:center;justify-content:space-between;gap:20px;margin-bottom:28px}.eyebrow{font-size:10px;color:var(--teal);letter-spacing:2px;text-transform:uppercase}.page-title{font-size:26px;font-weight:700;margin:5px 0}.subtitle{color:var(--muted);font-size:13px}.top-actions{display:flex;gap:8px;align-items:center}
.view{display:none}.view.active{display:block}.hero{padding:25px 28px;border:1px solid #28516a;border-radius:16px;background:linear-gradient(112deg,#102d3d 0%,#11243a 55%,#17233b 100%);position:relative;overflow:hidden;margin-bottom:18px}
.hero:after{content:"";position:absolute;width:230px;height:230px;border:1px solid #42dfc122;border-radius:50%;right:5%;top:-100px;box-shadow:0 0 0 28px #42dfc10a,0 0 0 58px #42dfc108}
.hero h2{font-size:22px;margin:0 0 7px}.hero p{color:#a6bfd6;margin:0;font-size:13px;max-width:680px;line-height:1.7}.hero .hero-tag{display:inline-block;color:var(--teal);font-size:10px;letter-spacing:1.8px;margin-bottom:10px}
.stats{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:13px;margin-bottom:18px}.stat,.panel{background:linear-gradient(145deg,#111f32,#0e1929);border:1px solid var(--line);border-radius:13px}.stat{padding:16px}.stat .k{font-size:11px;color:var(--muted)}.stat .v{font-size:19px;font-weight:700;margin:7px 0 3px}.stat .sub{font-size:10px;color:#6f8ba9}
.grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:14px}.panel{padding:19px;min-width:0;margin-bottom:14px}.panel h2{font-size:15px;margin:0 0 14px;display:flex;align-items:center;gap:9px}.panel h2:before{content:"";width:3px;height:17px;border-radius:3px;background:var(--teal)}
.panel p{margin:0 0 12px}.row{display:flex;gap:9px;align-items:center}.row>*{flex:1;min-width:0}.actions{display:flex;gap:8px;flex-wrap:wrap;margin-top:4px}.status{padding:12px 15px;background:#0d1c2c;border:1px solid #24445a;border-radius:10px;color:#bde9e7;font-size:12px;margin-bottom:18px;line-height:1.5}
pre{white-space:pre-wrap;overflow:auto;max-height:280px;background:#081321;border:1px solid #1c3048;padding:12px;border-radius:9px;font-size:11px;color:#b7cbe1;line-height:1.55;margin:8px 0 0}
#hookReadiness{display:none;margin-top:12px;padding:13px;border:1px solid #28516a;background:#0b1b2b;border-radius:9px;font-size:12px;line-height:1.7;overflow-wrap:anywhere}#hookReadiness.show{display:block}.good{color:var(--teal)}.bad{color:var(--danger)}
.preview-heading{display:flex;justify-content:space-between;align-items:center;gap:12px;margin-bottom:14px}.preview-heading h2{margin-bottom:5px}.preview-status{font-size:10px;letter-spacing:1.3px;color:var(--muted);white-space:nowrap}.preview-status i{display:inline-block;width:8px;height:8px;border-radius:50%;background:#60748c;margin-right:7px}.preview-status.live{color:var(--teal)}.preview-status.live i{background:var(--teal);box-shadow:0 0 12px #42dfc1}.preview-stage{min-height:250px;max-height:560px;display:flex;align-items:center;justify-content:center;overflow:hidden;background:#050a12;border:1px solid #263d57;border-radius:10px}.preview-stage img{display:none;max-width:100%;max-height:540px;object-fit:contain}.preview-stage img.ready{display:block}.preview-stage #previewPlaceholder{padding:24px;text-align:center;color:#829bb7;font-size:13px}.preview-metrics{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px;margin-top:12px}.preview-metrics>div{background:#0a1727;border:1px solid #20364e;border-radius:9px;padding:10px;min-width:0}.preview-metrics small{display:block;color:#829bb7;font-size:10px}.preview-metrics strong{display:block;margin-top:5px;font-size:14px;color:#dcecff;overflow-wrap:anywhere}@media(max-width:620px){.preview-metrics{grid-template-columns:repeat(2,minmax(0,1fr))}.preview-heading{align-items:flex-start;flex-direction:column}}\n.full{grid-column:1/-1}.section-note{font-size:11px;color:#7893b2;margin-top:9px;line-height:1.6}
@media(max-width:900px){.app{grid-template-columns:76px minmax(0,1fr)}.sidebar{padding:20px 9px}.brand{justify-content:center;padding:0}.brand-copy,.nav-label,.nav button .nav-text,.sidebar-foot{display:none}.nav button{justify-content:center;padding:13px}.nav button .ico{font-size:17px}.stats{grid-template-columns:repeat(2,minmax(0,1fr))}}
@media(max-width:620px){.app{display:block}.sidebar{position:sticky;top:0;z-index:4;flex-direction:row;align-items:center;padding:8px;border-right:0;border-bottom:1px solid var(--line)}.brand{display:none}.nav{display:flex;justify-content:space-around;width:100%;gap:2px}.nav button{padding:10px 8px}.nav button .nav-text{display:none}main{padding:20px 13px}.topbar{align-items:flex-start}.grid{grid-template-columns:1fr}.stats{gap:8px}.stat{padding:12px}.hero{padding:20px}.top-actions{display:none}}
</style></head><body>
<div class="app">
<aside class="sidebar">
 <div class="brand"><div class="brand-mark">M</div><div class="brand-copy"><strong>MACROSUITE</strong><small>DMO VISUAL AUTOMATION</small></div></div>
 <div><div class="nav-label">WORKSPACE</div><nav class="nav">
  <button class="active" data-view="dashboard"><span class="ico">◈</span><span class="nav-text">Dashboard</span></button>
  <button data-view="game"><span class="ico">▣</span><span class="nav-text">Game Window</span></button>
  <button data-view="vision"><span class="ico">◉</span><span class="nav-text">Vision & Capture</span></button>
  <button data-view="macro"><span class="ico">⌘</span><span class="nav-text">Macro Controller</span></button>
  <button data-view="monitor"><span class="ico">▤</span><span class="nav-text">Monitor & Tools</span></button>
  <button data-view="logs"><span class="ico">≡</span><span class="nav-text">System Logs</span></button>
 </nav></div>
 <div class="sidebar-foot"><div class="hint"><span class="live-dot"></span>Controller connected</div><div class="hint" style="margin-top:6px">WPF Engine · WebView2</div></div>
</aside>
<main>
 <header class="topbar"><div><div class="eyebrow">CONTROL CENTER / DMO</div><div class="page-title" id="pageTitle">Dashboard</div><div class="subtitle">Unified capture, vision and automation workspace</div></div><div class="top-actions"><button class="secondary" onclick="send('refreshWindows')">↻ Refresh Windows</button></div></header>
 <div class="status" id="status">กำลังเชื่อมต่อ Main WPF...</div>
 <section class="view active" id="view-dashboard">
  <div class="hero"><div class="hero-tag">MACROSUITE INTEGRATED PLATFORM</div><h2>DMO Visual Macro Control Center</h2><p>จัดการหน้าต่างเกม ระบบจับภาพ วิเคราะห์ภาพ และ Macro จากพื้นที่ควบคุมเดียว พร้อมแสดงสถานะของแต่ละระบบอย่างชัดเจน</p></div>
  <div class="stats">
   <div class="stat"><div class="k">TARGET WINDOW</div><div class="v" id="dashTarget">Not selected</div><div class="sub" id="dashPid">เลือกหน้าต่างเกมเพื่อเริ่มต้น</div></div>
   <div class="stat"><div class="k">CAPTURE BACKEND</div><div class="v" id="dashCapture">Stopped</div><div class="sub" id="dashFrames">Frames: 0</div></div>
   <div class="stat"><div class="k">MACRO ENGINE</div><div class="v" id="dashMacro">Idle</div><div class="sub">Search → HP100 → Attack → HP0</div></div>
   <div class="stat"><div class="k">HOOK PACKAGE</div><div class="v" id="dashHook">Not checked</div><div class="sub">x86 helper + DMO hook DLL</div></div>
  </div>
  <div class="grid"><div class="panel"><h2>Quick Actions</h2><p class="hint">เริ่มต้นด้วยการค้นหาและเลือกหน้าต่างเกม</p><div class="actions"><button onclick="send('refreshWindows')">Find Game Window</button><button class="secondary" onclick="showView('game')">Configure Target</button><button class="secondary" onclick="showView('vision')">Capture Settings</button></div></div>
  <div class="panel"><h2>System Overview</h2><div class="hint">Capture: WGC primary with GDI fallback</div><div class="hint">Diagnostics: DmoDiag + DwmCap</div><div class="hint">Frame transport: SharedFrameRing v2</div><div class="hint">Hook architecture: x86 helper for DMO</div></div></div>
 </section>
 <section class="view" id="view-game">
  <div class="panel"><h2>Target Window</h2><p class="hint">ค้นหาและเลือกหน้าต่าง Digimon Masters Online ที่ต้องการควบคุม</p><div class="actions"><button onclick="send('refreshWindows')">Refresh Windows</button></div>
  <select id="windows"><option value="">เลือกหน้าต่างเกม</option></select><button onclick="send('selectWindow',{hwnd:val('windows')})">Select Target</button>
  <div id="selected" class="section-note">ยังไม่ได้เลือกหน้าต่าง</div></div>
  <div class="panel"><h2>Environment Diagnostics</h2><p class="hint">ตรวจสอบความพร้อมของระบบจับภาพและ Desktop Composition</p><button class="secondary" onclick="send('diagnostics')">Run DmoDiag + DwmCap</button><pre id="diagnostics">ยังไม่มีผล Diagnostics</pre></div>
 </section>
 <section class="view" id="view-vision">
  <div class="panel">
   <div class="preview-heading"><div><h2>Live Capture Preview</h2><div class="hint">ภาพล่าสุดจาก Capture Provider · จำกัดการส่ง WebView2 สูงสุด 5 FPS</div></div><span class="preview-status" id="previewState"><i id="previewDot"></i> STOPPED</span></div>
   <div class="preview-stage"><img id="capturePreview" alt="Live game capture preview"><div id="previewPlaceholder">ยังไม่มี Frame — เลือกหน้าต่างเกมแล้วกด Start Capture</div></div>
   <div class="preview-metrics">
    <div><small>Resolution</small><strong id="previewResolution">—</strong></div>
    <div><small>Capture FPS จริง</small><strong id="captureFps">—</strong></div>
    <div><small>Backend</small><strong id="previewBackend">—</strong></div>
    <div><small>Latest Frame</small><strong id="latestFrame">—</strong></div>
   </div>
   <div class="section-note" id="previewError">Frame status: waiting</div>
  </div>
  <div class="grid">
   <div class="panel"><h2>Capture Controls</h2><label>Target Capture FPS</label><input id="fps" type="number" value="30" min="1" max="120">
    <label>Shared Memory Producer (optional)</label><input id="producer" placeholder="MacroSuite.FrameGrab.1234">
    <div class="actions"><button id="startCaptureButton" onclick="send('startCapture',{fps:+val('fps'),producerName:val('producer')})">Start Capture</button><button id="stopCaptureButton" class="warn" onclick="send('stopCapture')">Stop Capture</button></div>
    <div id="frames" class="section-note">Frames received: 0</div>
   </div>
   <div class="panel"><h2>Capture Pipeline</h2><div class="hint">Primary: Windows Graphics Capture Provider (WGC)</div><div class="hint">Fallback: GDI BitBlt Provider when appropriate</div><div class="hint">Diagnostics: DmoDiag + DwmCap</div><div class="hint">FrameGrab: optional Shared Memory Producer</div><div class="hint">Preview: latest frame only · JPEG quality 65 · max width 960 px · max 5 FPS</div></div>
  </div>
 </section>
 <section class="view" id="view-macro">
  <div class="panel"><h2>Macro Controller</h2><div class="grid">
   <div><label>Input Method</label><div class="section-note">DirectInput Hook only · x86 Helper + DmoHookPipe.dll · background input</div></div>
   <div><label>Detection Threshold</label><input id="threshold" type="number" value="0.80" step="0.01"></div>
   <div><label>Search Template Path</label><div class="file-row"><input id="search" placeholder="Search template path"><button class="secondary" onclick="browseTemplate('search')">Browse</button></div></div>
   <div><label>HP100 Template Path</label><div class="file-row"><input id="hp100" placeholder="HP100 template path"><button class="secondary" onclick="browseTemplate('hp100')">Browse</button></div></div>
   <div><label>HP0 Template Path</label><div class="file-row"><input id="hp0" placeholder="HP0 template path"><button class="secondary" onclick="browseTemplate('hp0')">Browse</button></div></div>
   <div><label>Loop Delay (seconds)</label><input id="delay" type="number" value="0.12" step="0.01"></div>
   <div><label>Target Key</label><input id="target" value="TAB" placeholder="Target key"></div>
  </div>
  <div class="panel subpanel"><h3>Attack Keys</h3><p class="hint">เลือกปุ่มโจมตีแต่ละปุ่มได้อย่างอิสระ ระบบจะส่งเฉพาะปุ่มที่ติ๊กไว้ตามลำดับ</p>
   <div class="check-grid">
    <label class="check"><input type="checkbox" id="attackKey1" value="1" checked> 1</label>
    <label class="check"><input type="checkbox" id="attackKey2" value="2"> 2</label>
    <label class="check"><input type="checkbox" id="attackKeyF1" value="F1"> F1</label>
    <label class="check"><input type="checkbox" id="attackKeyF2" value="F2"> F2</label>
    <label class="check"><input type="checkbox" id="attackKeyF3" value="F3"> F3</label>
    <label class="check"><input type="checkbox" id="attackKeyF4" value="F4"> F4</label>
    <label class="check"><input type="checkbox" id="attackKeyF5" value="F5"> F5</label>
    <label class="check"><input type="checkbox" id="attackKeyF6" value="F6"> F6</label>
   </div>
  </div>
  <div class="panel subpanel"><h3>Counter Loop</h3>
   <div class="counter-config"><label class="check"><input type="checkbox" id="counterEnabled"> เปิดใช้งานตัวนับรอบ</label>
    <div><label for="counterTarget">จำนวนรอบก่อนใช้ชุดปุ่ม</label><input id="counterTarget" type="number" min="1" max="9999" value="10"></div>
   </div>
   <div id="counterDisplay" class="section-note">Counter: ปิดใช้งาน</div>
   <p class="hint">นับ 1 เมื่อยืนยัน HP0 ต่อเนื่องครบ 2 เฟรม เมื่อครบจำนวนที่กำหนด จะส่ง 7 → 8 → F7 → F8 แล้วเริ่มนับใหม่</p>
  </div>
  <div class="actions"><button onclick="startMacro()">Start Macro</button><button class="warn" onclick="send('stopMacro')">Stop Macro</button></div>
  <div id="macro" class="section-note">Macro not running</div></div>
 </section>
 <section class="view" id="view-monitor">
  <div class="grid"><div class="panel"><h2>FrameGrab Reader</h2><p class="hint">เชื่อมต่อ Shared Memory Producer ที่รองรับ SharedFrameRing v2 — ภาพจะแสดงใน Live Capture Preview</p><input id="reader" placeholder="Shared Memory name"><div class="actions"><button onclick="send('connectFrameReader',{name:val('reader')})">Connect Reader</button><button class="secondary" onclick="send('disconnectFrameReader')">Disconnect</button></div><div id="readerStatus" class="section-note">Reader disconnected</div></div>
  <div class="panel"><h2>Foreground Input Diagnostics</h2><p class="hint">เครื่องมือทดสอบ Foreground เท่านั้น ไม่ใช่ช่องทางส่งปุ่มของ Macro; Macro ใช้ x86 DirectInput Hook เท่านั้น</p><button onclick="if(confirm('อนุญาตให้ทดสอบ input กับหน้าต่างเป้าหมายหรือไม่?'))send('inputTest')">Run ForegroundInputTest</button><pre id="inputResults">ยังไม่มีผล Input Test</pre></div>
  <div class="panel full"><h2>Injector / Hook Readiness</h2><p class="hint">DMO เป็น x86 จึงใช้ DmoHookPipe.dll ผ่าน helper x86 แยก process; การพบไฟล์ยังไม่ถือว่าผ่าน runtime injection</p><button class="secondary" onclick="send('hookStatus')">Show Hook Readiness</button><div id="hookReadiness"></div></div></div>
 </section>
 <section class="view" id="view-logs"><div class="panel"><h2>System Log</h2><pre id="log"></pre></div></section>
</main></div>
<script>
const val=id=>document.getElementById(id).value;
const send=(command,data={})=>window.chrome.webview.postMessage({command,...data});
const titles={dashboard:"Dashboard",game:"Game Window",vision:"Vision & Capture",macro:"Macro Controller",monitor:"Monitor & Tools",logs:"System Logs"};
function showView(name){document.querySelectorAll('.view').forEach(v=>v.classList.toggle('active',v.id==='view-'+name));document.querySelectorAll('.nav button').forEach(b=>b.classList.toggle('active',b.dataset.view===name));document.getElementById('pageTitle').textContent=titles[name]||"Dashboard";}
document.querySelectorAll('.nav button').forEach(b=>b.addEventListener('click',()=>showView(b.dataset.view)));
function browseTemplate(templateId){send('browseTemplate',{templateId});}
function startMacro(){
 const attackKeys=['attackKey1','attackKey2','attackKeyF1','attackKeyF2','attackKeyF3','attackKeyF4','attackKeyF5','attackKeyF6'].filter(id=>document.getElementById(id).checked).map(id=>document.getElementById(id).value);
 const counterEnabled=document.getElementById('counterEnabled').checked;
 const counterTarget=Math.max(1,Math.min(9999,parseInt(val('counterTarget'),10)||10));
 document.getElementById('counterDisplay').textContent=counterEnabled?'Counter: 0 / '+counterTarget:'Counter: ปิดใช้งาน';
 send('startMacro',{searchTemplate:val('search'),hp100Template:val('hp100'),hp0Template:val('hp0'),attackKeys,attackKey:attackKeys[0]||'',targetKey:val('target'),threshold:+val('threshold'),loopDelay:+val('delay'),counterEnabled,counterTarget});
}
window.chrome.webview.addEventListener('message',e=>{
 const m=e.data,d=m.data;
 if(m.type==='templateSelected'){document.getElementById(d.templateId).value=d.path;}
 if(m.type==='counterStatus'){document.getElementById('counterDisplay').textContent='Counter: '+d.current+' / '+d.total;}
 if(m.type==='status')document.getElementById('status').textContent=d;
 if(m.type==='error')log('ERROR: '+d);
 if(m.type==='log')log(d);
 if(m.type==='windows'){const s=document.getElementById('windows');s.innerHTML='<option value="">เลือกหน้าต่างเกม</option>';d.forEach(w=>{const o=document.createElement('option');o.value=w.hwnd;o.textContent=w.title+' | '+w.executable+' | PID '+w.processId;s.appendChild(o);});}
 if(m.type==='selected'){document.getElementById('selected').textContent=d.title+' | '+d.className+' | PID '+d.processId+' | '+d.hwnd;document.getElementById('dashTarget').textContent=d.title;document.getElementById('dashPid').textContent='PID '+d.processId+' · '+d.hwnd;}
 if(m.type==='diagnostics')document.getElementById('diagnostics').textContent=JSON.stringify(d,null,2);
 if(m.type==='frames'){document.getElementById('frames').textContent='Frames received: '+d;document.getElementById('dashFrames').textContent='Frames: '+d;}
 if(m.type==='captureState'){const state=document.getElementById('previewState');state.classList.toggle('live',!!d.running);state.innerHTML='<i id="previewDot"></i> '+(d.running?'CAPTURING':'STOPPED');document.getElementById('previewBackend').textContent=d.backend||'—';document.getElementById('dashCapture').textContent=d.running?(d.backend||'Running'):'Stopped';if(!d.running){const img=document.getElementById('capturePreview');img.removeAttribute('src');img.classList.remove('ready');document.getElementById('previewPlaceholder').style.display='block';document.getElementById('previewResolution').textContent='—';document.getElementById('captureFps').textContent='—';document.getElementById('latestFrame').textContent='—';document.getElementById('previewError').textContent='Capture stopped';}}
 if(m.type==='previewFrame'){const img=document.getElementById('capturePreview');img.src=d.image;img.classList.add('ready');document.getElementById('previewPlaceholder').style.display='none';document.getElementById('previewState').classList.add('live');document.getElementById('previewState').innerHTML='<i></i> LIVE';document.getElementById('previewResolution').textContent=d.width+' × '+d.height;document.getElementById('captureFps').textContent=d.captureFps+' FPS';document.getElementById('previewBackend').textContent=d.backend||'—';document.getElementById('latestFrame').textContent='#'+d.frameId+' · '+d.timestamp;document.getElementById('frames').textContent='Frames received: '+d.totalFrames;document.getElementById('dashCapture').textContent=d.backend||'Running';document.getElementById('dashFrames').textContent='Frames: '+d.totalFrames;document.getElementById('previewError').textContent='Latest frame received at '+d.timestamp+' · Preview delivery ≤ 5 FPS';}
 if(m.type==='previewError'){document.getElementById('previewError').textContent='Preview error: '+d;log('Preview error: '+d);}

 if(m.type==='status'&&String(d).includes('Capture started'))document.getElementById('dashCapture').textContent='Running';
 if(m.type==='status'&&String(d).includes('Capture stopped'))document.getElementById('dashCapture').textContent='Stopped';
 if(m.type==='macroStatus'){document.getElementById('macro').textContent=JSON.stringify(d);document.getElementById('dashMacro').textContent=d.state||"Running";}
 if(m.type==='telemetry')log('Telemetry: '+d);
 if(m.type==='inputResults')document.getElementById('inputResults').textContent=JSON.stringify(d,null,2);
 if(m.type==='readerStatus')document.getElementById('readerStatus').textContent=d;
 if(m.type==='frameRead')document.getElementById('readerStatus').textContent='Seq '+d.producerSeq+' · '+d.width+'x'+d.height+' · stride '+d.stride;
 if(m.type==='hookReadiness'){const box=document.getElementById('hookReadiness');box.classList.add('show');box.innerHTML='<strong class="'+(d.ready?'good':'bad')+'">'+(d.ready?'PACKAGE READY':'PACKAGE INCOMPLETE')+'</strong><div>'+d.message+'</div><div>Helper: '+(d.helperExists?'พบไฟล์':'ไม่พบไฟล์')+' · DLL: '+(d.dllExists?'พบไฟล์':'ไม่พบไฟล์')+'</div><div class="hint">Helper path: '+d.helperPath+'</div><div class="hint">DLL path: '+d.dllPath+'</div>';document.getElementById('dashHook').textContent=d.ready?'Ready':'Incomplete';}
});
function log(s){const p=document.getElementById('log');p.textContent+=String(s)+'\n';p.scrollTop=p.scrollHeight;}
</script></body></html>
""";
}