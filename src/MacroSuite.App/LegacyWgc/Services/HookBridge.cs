using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace DMO.VisualMacro.Services;

/// <summary>Owns the per-target-process DirectInput hook DLL and its private named-pipe channel.</summary>
public sealed class HookBridge : IDisposable
{
    private const uint ProcessCreateThread = 0x0002, ProcessQueryInformation = 0x0400,
        ProcessVmOperation = 0x0008, ProcessVmRead = 0x0010, ProcessVmWrite = 0x0020;
    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, PageReadWrite = 0x04;
    private const uint WaitObject0 = 0, WaitTimeout = 258;
    private readonly object _gate = new();
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private int _pid;
    private IntPtr _remoteModule;
    private bool _disposed;
    private readonly string _dllPath = Path.Combine(AppContext.BaseDirectory, "DmoHookPipe.dll");

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint allocationType, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, UIntPtr stackSize, IntPtr start, IntPtr parameter, uint flags, out uint threadId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    public void SendSequence(IntPtr hwnd, string sequence, double keyDelay, CancellationToken token, Action<string> log)
    {
        uint pid = GetWindowThreadProcessId(hwnd, out uint processId) == 0 ? 0 : processId;
        if (pid == 0) throw new InvalidOperationException("ไม่สามารถอ่าน PID จาก HWND สำหรับ DirectInput Hook");
        EnsureConnected((int)pid);
        foreach (string key in BackgroundInput.ParseKeys(sequence))
        {
            token.ThrowIfCancellationRequested();
            uint vk = ToVirtualKey(key);
            uint scan = MapVirtualKeyW(vk, 0x4);
            uint ext = (scan >> 8) == 0xE0 ? 1u : 0u;
            bool downAttempted = false;
            try
            {
                downAttempted = true;
                SendCommand($"KD {vk} {scan & 0xFF} {ext}");
                token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(35));
                token.ThrowIfCancellationRequested();
            }
            finally { if (downAttempted) { try { SendCommand($"KU {vk} {scan & 0xFF} {ext}"); } catch when (token.IsCancellationRequested) { } } }
            if (keyDelay > 0) token.WaitHandle.WaitOne(TimeSpan.FromSeconds(keyDelay));
            token.ThrowIfCancellationRequested();
            log($"DirectInput Hook ส่ง {key} ไป PID={pid} (device overlay; ไม่แย่ง focus)");
        }
    }

    private void EnsureConnected(int pid)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pipe?.IsConnected == true && _pid == pid) return;
            DisconnectPipe();
            if (!File.Exists(_dllPath)) throw new FileNotFoundException("ไม่พบ DmoHookPipe.dll; กรุณา Build ด้วย build_release.ps1", _dllPath);
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) throw new InvalidOperationException("เกมปิดไปแล้ว");
            using var handle = new SafeProcessHandle(OpenProcess(ProcessCreateThread | ProcessQueryInformation | ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, pid));
            if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "เปิด process สำหรับ DirectInput Hook ไม่สำเร็จ");
            if (!IsWow64Process2(handle.DangerousGetHandle(), out ushort processMachine, out ushort nativeMachine))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "ตรวจสอบ architecture ของเกมไม่สำเร็จ");
            if (processMachine != 0 || nativeMachine != 0x8664)
                throw new PlatformNotSupportedException($"DirectInput Hook รองรับเฉพาะ process x64 (processMachine=0x{processMachine:X4}, nativeMachine=0x{nativeMachine:X4})");

            _remoteModule = FindRemoteModule(process, "DmoHookPipe.dll");
            if (_remoteModule == IntPtr.Zero)
            {
                InjectLibrary(handle.DangerousGetHandle(), _dllPath);
                process.Refresh();
                _remoteModule = FindRemoteModule(process, "DmoHookPipe.dll");
                if (_remoteModule == IntPtr.Zero) throw new InvalidOperationException("LoadLibrary สำเร็จแต่ค้นหา DmoHookPipe.dll ใน process เป้าหมายไม่พบ");
            }
            _pid = pid;
            InvokeRemoteExport(handle.DangerousGetHandle(), _remoteModule, "DmoHookInitialize", _dllPath);

            _pipe = new NamedPipeClientStream(".", $"DmoMacroHook.v1.{pid}", PipeDirection.InOut, PipeOptions.None);
            _pipe.Connect(8000);
            _pipe.ReadTimeout = 5000;
            _pipe.WriteTimeout = 5000;
            _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            _writer.WriteLine($"HELLO 1 {pid}");
            string? response = _reader.ReadLine();
            if (response != "OK 1") { DisconnectPipe(); throw new InvalidOperationException($"DirectInput Hook handshake ไม่ผ่าน: {response ?? "no response"}"); }
        }
    }

    private void SendCommand(string command)
    {
        lock (_gate)
        {
            if (_writer is null || _reader is null || _pipe?.IsConnected != true)
                throw new IOException("DirectInput Hook pipe ไม่ได้เชื่อมต่อ");
            _writer.WriteLine(command);
            string? response = _reader.ReadLine();
            if (response != "OK") throw new IOException($"Hook command '{command}' failed: {response ?? "no response"}");
        }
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

    private static IntPtr FindRemoteModule(Process process, string name)
    {
        try { foreach (ProcessModule module in process.Modules) if (string.Equals(module.ModuleName, name, StringComparison.OrdinalIgnoreCase)) return module.BaseAddress; }
        catch (Exception ex) { throw new InvalidOperationException("อ่าน module list ของ process เป้าหมายไม่ได้", ex); }
        return IntPtr.Zero;
    }

    private static void InjectLibrary(IntPtr process, string path)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(path + "\0");
        IntPtr remote = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)bytes.Length, MemCommit | MemReserve, PageReadWrite);
        if (remote == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "VirtualAllocEx failed");
        bool threadMayRead = false;
        try
        {
            if (!WriteProcessMemory(process, remote, bytes, (UIntPtr)bytes.Length, out UIntPtr written) || written.ToUInt64() != (ulong)bytes.Length)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "WriteProcessMemory failed");
            IntPtr kernel = GetModuleHandleW("kernel32.dll");
            IntPtr loadLibrary = GetProcAddress(kernel, "LoadLibraryW");
            if (loadLibrary == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "LoadLibraryW address not found");
            threadMayRead = true;
            bool completed = RunRemote(process, loadLibrary, remote, 10000, "LoadLibraryW");
            threadMayRead = !completed;
            if (!completed) throw new TimeoutException("LoadLibraryW ยังทำงานอยู่; เก็บ remote path buffer ไว้เพื่อไม่ให้ thread อ่านหน่วยความจำที่ถูกคืน");
        }
        finally { if (!threadMayRead) VirtualFreeEx(process, remote, UIntPtr.Zero, MemRelease); }
    }

    private static void InvokeRemoteExport(IntPtr process, IntPtr remoteModule, string export, string localPath, bool requireNonZero = true)
    {
        IntPtr localModule = NativeLibrary.Load(localPath);
        try
        {
            IntPtr localFunction = NativeLibrary.GetExport(localModule, export);
            long rva = localFunction.ToInt64() - localModule.ToInt64();
            IntPtr remoteFunction = new(remoteModule.ToInt64() + rva);
            if (!RunRemote(process, remoteFunction, IntPtr.Zero, 10000, export, requireNonZero))
                throw new TimeoutException($"Remote export {export} timed out");
        }
        finally { NativeLibrary.Free(localModule); }
    }

    private static bool RunRemote(IntPtr process, IntPtr function, IntPtr parameter, uint timeout, string label, bool requireNonZero = true)
    {
        IntPtr thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, function, parameter, 0, out _);
        if (thread == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), $"CreateRemoteThread({label}) failed");
        try
        {
            uint wait = WaitForSingleObject(thread, timeout);
            if (wait == WaitTimeout) return false;
            if (wait != WaitObject0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), $"WaitForSingleObject({label}) failed");
            if (!GetExitCodeThread(thread, out uint exitCode) || (requireNonZero && exitCode == 0))
                throw new InvalidOperationException($"Remote operation {label} returned failure (0x{exitCode:X8})");
            return true;
        }
        finally { CloseHandle(thread); }
    }

    private void DisconnectPipe()
    {
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _writer = null; _reader = null; _pipe = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisconnectPipe();
            if (_pid > 0 && _remoteModule != IntPtr.Zero)
            {
                try
                {
                    using var process = Process.GetProcessById(_pid);
                    using var handle = new SafeProcessHandle(OpenProcess(ProcessCreateThread | ProcessQueryInformation | ProcessVmOperation, false, _pid));
                    if (!handle.IsInvalid)
                    {
                        InvokeRemoteExport(handle.DangerousGetHandle(), _remoteModule, "DmoHookShutdown", _dllPath);
                        IntPtr kernel = GetModuleHandleW("kernel32.dll");
                        IntPtr freeLibrary = GetProcAddress(kernel, "FreeLibrary");
                        if (freeLibrary != IntPtr.Zero) RunRemote(handle.DangerousGetHandle(), freeLibrary, _remoteModule, 5000, "FreeLibrary");
                    }
                }
                catch { /* Target may have exited; Windows will release its modules. */ }
            }
            _pid = 0; _remoteModule = IntPtr.Zero;
        }
    }

    private sealed class SafeProcessHandle : IDisposable
    {
        public IntPtr Handle { get; }
        public bool IsInvalid => Handle == IntPtr.Zero;
        public SafeProcessHandle(IntPtr handle) => Handle = handle;
        public IntPtr DangerousGetHandle() => Handle;
        public void Dispose() { if (Handle != IntPtr.Zero) CloseHandle(Handle); }
    }
}
