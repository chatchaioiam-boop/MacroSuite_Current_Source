using System.IO;
using System.IO;
using System.IO.Pipes;
using MacroSuite.Injector;

namespace MacroSuite.App.Services;

public sealed class HookClient : IAsyncDisposable
{
    NamedPipeServerStream? _server;
    CancellationTokenSource? _cts;
    public string PipeName { get; } = $"\\\\.\\pipe\\MacroSuite.Hook.{Environment.ProcessId}";
    public bool Connected { get; private set; }
    public event EventHandler<(string Kind, int Vk)>? KeySignal;

    public async Task<(bool Ok, string Detail)> InjectAndConnectAsync(nint hwnd, string dllPath)
    {
        _server = new NamedPipeServerStream($"MacroSuite.Hook.{Environment.ProcessId}", PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _cts = new CancellationTokenSource();

        var res = NativeInjector.InjectIntoWindow(hwnd, dllPath);
        if (!res.Ok) { await DisposeAsync(); return (false, res.Detail); }

        var wait = _server.WaitForConnectionAsync(_cts.Token);
        if (await Task.WhenAny(wait, Task.Delay(4000)) != wait)
        { await DisposeAsync(); return (false, "DLL โหลดแล้วแต่ไม่เชื่อมท่อ (export/pipe name ไม่ตรง?)"); }

        Connected = true;
        _ = Task.Run(PumpAsync);
        return (true, res.Detail);
    }

    async Task PumpAsync()
    {
        using var reader = new StreamReader(_server!);
        try
        {
            while (!_cts!.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token);
                if (line is null) break;
                var parts = line.Split('=', 2);
                if (parts.Length == 2 && int.TryParse(parts[1], out int vk))
                    KeySignal?.Invoke(this, (parts[0], vk));
            }
        }
        catch { }
        finally { Connected = false; }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        try { if (_server?.IsConnected == true) _server.Disconnect(); } catch { }
        try { _server?.Dispose(); } catch { }
        _server = null;
        Connected = false;
        await Task.CompletedTask;
    }
}