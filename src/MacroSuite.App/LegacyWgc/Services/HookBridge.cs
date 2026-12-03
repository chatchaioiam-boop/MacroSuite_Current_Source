using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DMO.VisualMacro.Services;

/// <summary>
/// x64 WPF-side client for the isolated x86 DMO hook host.
/// The helper owns all cross-bitness injection and the target-side named-pipe client.
/// </summary>
public sealed class HookBridge : IDisposable
{
    private readonly object _gate = new();
    private readonly string _helperPath = Path.Combine(AppContext.BaseDirectory, "hooks", "MacroSuite.DmoHook.Helper.exe");
    private readonly string _dllPath = Path.Combine(AppContext.BaseDirectory, "hooks", "DmoHookPipe.dll");
    private Process? _helper;
    private StreamWriter? _helperInput;
    private StreamReader? _helperOutput;
    private Task<string>? _helperError;
    private int _pid;
    private bool _disposed;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    public void SendSequence(IntPtr hwnd, string sequence, double keyDelay, CancellationToken token, Action<string> log)
    {
        uint threadId = GetWindowThreadProcessId(hwnd, out uint processId);
        if (threadId == 0 || processId == 0 || processId > int.MaxValue)
            throw new InvalidOperationException("ไม่สามารถอ่าน PID จาก HWND สำหรับ DirectInput Hook");

        EnsureConnected((int)processId, log);
        foreach (string key in BackgroundInput.ParseKeys(sequence))
        {
            token.ThrowIfCancellationRequested();
            uint vk = ToVirtualKey(key);
            uint mapped = MapVirtualKeyW(vk, 0x4);
            uint scan = mapped & 0xFF;
            uint extended = ((mapped >> 8) == 0xE0 || (mapped >> 8) == 0xE1) ? 1u : 0u;
            bool downAttempted = false;
            try
            {
                SendCommand("CLEAR");
                downAttempted = true;
                SendCommand($"KD {vk} {scan} {extended}");
                token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(35));
                token.ThrowIfCancellationRequested();
                string observation = SendCommand("STATUS");
                if (observation == "INPUT_SEEN 1")
                    log($"DirectInput รับสถานะปุ่ม {key} แล้ว (GetDeviceState observed) · PID={processId}");
                else
                    log($"ส่งปุ่ม {key} เข้า Hook แล้ว แต่ยังไม่พบ DirectInput GetDeviceState อ่านสถานะปุ่ม · PID={processId}");
            }
            finally
            {
                if (downAttempted)
                {
                    try { SendCommand($"KU {vk} {scan} {extended}"); }
                    catch when (token.IsCancellationRequested) { }
                }
            }

            if (keyDelay > 0) token.WaitHandle.WaitOne(TimeSpan.FromSeconds(keyDelay));
            token.ThrowIfCancellationRequested();
            log($"DirectInput Hook ส่ง {key} ไป PID={processId} ผ่าน x86 helper (ไม่แย่ง focus)");
        }
    }

    private void EnsureConnected(int pid, Action<string> log)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_helper is { HasExited: false } && _pid == pid) return;

            StopHelperLocked();
            if (!File.Exists(_helperPath))
                throw new FileNotFoundException("ไม่พบ x86 helper; ต้อง build/publish MacroSuite.DmoHook.Helper", _helperPath);
            if (!File.Exists(_dllPath))
                throw new FileNotFoundException("ไม่พบ x86 DmoHookPipe.dll; ต้อง build DmoHookPipe ด้วย Platform=Win32", _dllPath);

            using (var target = Process.GetProcessById(pid))
            {
                if (target.HasExited) throw new InvalidOperationException("เกมปิดไปแล้ว");
            }

            var start = new ProcessStartInfo
            {
                FileName = _helperPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            start.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(_dllPath);

            _helper = Process.Start(start) ?? throw new InvalidOperationException("เริ่ม x86 DMO Hook helper ไม่สำเร็จ");
            _helperInput = _helper.StandardInput;
            _helperOutput = _helper.StandardOutput;
            _helperError = _helper.StandardError.ReadToEndAsync();

            string ready;
            try { ready = ReadLine(_helperOutput, TimeSpan.FromSeconds(35), "helper startup"); }
            catch
            {
                string error = ReadHelperError();
                StopHelperLocked();
                throw new InvalidOperationException("x86 DMO Hook helper เริ่มทำงานไม่สำเร็จ: " + error);
            }

            if (ready != "READY")
            {
                string error = ReadHelperError();
                StopHelperLocked();
                throw new InvalidOperationException("x86 DMO Hook helper ไม่พร้อม: " + ready + " " + error);
            }

            _pid = pid;
            log($"HOOK INJECTED: DmoHookPipe.dll โหลดใน PID={pid}; named-pipe handshake สำเร็จ");
        }
    }

    private string SendCommand(string command)
    {
        lock (_gate)
        {
            if (_helper is null || _helper.HasExited || _helperInput is null || _helperOutput is null)
                throw new IOException("x86 DMO Hook helper ไม่ได้ทำงาน");
            _helperInput.WriteLine(command);
            string response = ReadLine(_helperOutput, TimeSpan.FromSeconds(8), command);
            if (command == "STATUS")
            {
                if (response is not ("INPUT_SEEN 0" or "INPUT_SEEN 1"))
                    throw new IOException($"Hook status query ล้มเหลว: {response}");
                return response;
            }
            if (response != "OK")
                throw new IOException($"Hook command '{command}' ล้มเหลว: {response}");
            return response;
        }
    }

    private static string ReadLine(StreamReader reader, TimeSpan timeout, string operation)
    {
        try
        {
            return reader.ReadLineAsync().WaitAsync(timeout).GetAwaiter().GetResult()
                ?? throw new EndOfStreamException($"helper closed stdout during {operation}");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"หมดเวลารอ x86 helper: {operation}", ex);
        }
    }

    private string ReadHelperError()
    {
        try { return _helperError?.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult() ?? ""; }
        catch { return ""; }
    }

    private void StopHelperLocked()
    {
        if (_helper is null) return;
        if (!_helper.HasExited)
        {
            try
            {
                _helperInput?.WriteLine("SHUTDOWN");
                string response = _helperOutput is null
                    ? ""
                    : ReadLine(_helperOutput, TimeSpan.FromSeconds(25), "graceful shutdown");
                if (response != "STOPPED")
                    throw new InvalidOperationException("helper did not confirm remote hook shutdown: " + response);
                if (!_helper.WaitForExit(5000))
                    throw new TimeoutException("x86 helper ยังไม่ปิดหลังยืนยัน shutdown");
            }
            catch
            {
                // Do not terminate a helper that may still be responsible for safely
                // uninstalling hooks inside the game process.
                throw;
            }
        }

        _helperInput?.Dispose();
        _helperOutput?.Dispose();
        _helper.Dispose();
        _helper = null;
        _helperInput = null;
        _helperOutput = null;
        _helperError = null;
        _pid = 0;
    }

    private static uint ToVirtualKey(string key) => key switch
    {
        "TAB" => 0x09, "SPACE" => 0x20, "ENTER" => 0x0D, "ESC" => 0x1B, "PAUSE" => 0x13,
        "ALT" => 0x12, "CTRL" => 0x11, "SHIFT" => 0x10, "BACKSPACE" => 0x08, "DELETE" => 0x2E,
        "INSERT" => 0x2D, "HOME" => 0x24, "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
        "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
        _ when key.Length == 1 && char.IsLetterOrDigit(key[0]) => char.ToUpperInvariant(key[0]),
        _ when key.Length >= 2 && key[0] == 'F' && int.TryParse(key[1..], out int f) && f is >= 1 and <= 12 => (uint)(0x6F + f),
        _ => throw new ArgumentException($"ไม่รองรับปุ่ม {key} สำหรับ DirectInput Hook")
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed && _helper is null) return;
            _disposed = true;
            StopHelperLocked();
        }
    }
}
