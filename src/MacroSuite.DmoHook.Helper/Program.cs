using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace MacroSuite.DmoHook.Helper;

internal static class Program
{
    const uint ProcessCreateThread = 0x0002;
    const uint ProcessQueryInformation = 0x0400;
    const uint ProcessVmOperation = 0x0008;
    const uint ProcessVmRead = 0x0010;
    const uint ProcessVmWrite = 0x0020;
    const uint Synchronize = 0x00100000;
    const uint MemCommitReserve = 0x3000;
    const uint PageReadWrite = 0x04;
    const uint MemRelease = 0x8000;
    const uint WaitObject0 = 0;
    const uint SnapshotModule = 0x00000008;
    const uint SnapshotModule32 = 0x00000010;
    const ushort MachineUnknown = 0;
    const ushort MachineI386 = 0x014c;

    static int Main(string[] args)
    {
        if (IntPtr.Size != 4)
        {
            Console.Error.WriteLine("ERROR helper must run as x86");
            return 10;
        }
        if (args.Length != 2 || !int.TryParse(args[0], out int pid) || pid <= 0)
        {
            Console.Error.WriteLine("Usage: MacroSuite.DmoHook.Helper.exe <target-pid> <absolute-hook-dll-path>");
            return 11;
        }

        string dllPath;
        try { dllPath = Path.GetFullPath(args[1]); }
        catch (Exception ex) { Console.Error.WriteLine("ERROR invalid DLL path: " + ex.Message); return 12; }
        if (!File.Exists(dllPath))
        {
            Console.Error.WriteLine("ERROR Hook DLL not found: " + dllPath);
            return 13;
        }

        try { EnsureX86Dll(dllPath); }
        catch (Exception ex) { Console.Error.WriteLine("ERROR Hook DLL architecture: " + ex.Message); return 14; }

        try
        {
            using var process = new RemoteProcess(pid);
            process.LoadAndInitialize(dllPath);
            using var pipe = new NamedPipeClientStream(".", $"DmoMacroHook.v1.{pid}", PipeDirection.InOut);
            pipe.Connect(10000);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

            writer.WriteLine($"HELLO 1 {pid}");
            string? hello = reader.ReadLine();
            if (hello != "OK 1") throw new InvalidOperationException("Hook pipe handshake failed: " + (hello ?? "closed"));
            Console.WriteLine("READY");
            Console.Out.Flush();

            string? command;
            while ((command = Console.ReadLine()) is not null)
            {
                command = command.Trim();
                if (command.Length == 0) continue;
                if (command.Equals("SHUTDOWN", StringComparison.OrdinalIgnoreCase))
                {
                    try { writer.WriteLine("STOP"); _ = reader.ReadLine(); } catch { }
                    process.ShutdownAndUnload();
                    Console.WriteLine("STOPPED");
                    Console.Out.Flush();
                    return 0;
                }

                if (!IsAllowedCommand(command))
                {
                    Console.WriteLine("ERR COMMAND");
                    Console.Out.Flush();
                    continue;
                }

                writer.WriteLine(command);
                string? response = reader.ReadLine();
                Console.WriteLine(response ?? "ERR PIPE_CLOSED");
                Console.Out.Flush();
                if (response is null) return 20;
            }

            process.ShutdownAndUnload();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR " + ex);
            return 1;
        }
    }

    static void EnsureX86Dll(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt16() != 0x5A4D)
            throw new InvalidDataException("missing MZ signature");
        stream.Position = 0x3C;
        int peOffset = reader.ReadInt32();
        if (peOffset < 0x40 || peOffset > stream.Length - 6)
            throw new InvalidDataException("invalid PE header offset");
        stream.Position = peOffset;
        if (reader.ReadUInt32() != 0x00004550)
            throw new InvalidDataException("missing PE signature");
        ushort machine = reader.ReadUInt16();
        if (machine != MachineI386)
            throw new BadImageFormatException($"expected I386 (0x{MachineI386:X4}), found 0x{machine:X4}");
    }

    static bool IsAllowedCommand(string command)
    {
        if (command == "PING" || command == "STATUS" || command == "CLEAR") return true;
        string[] p = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 4 &&
               (p[0] == "KD" || p[0] == "KU") &&
               uint.TryParse(p[1], out uint vk) && vk <= 255 &&
               uint.TryParse(p[2], out uint scan) && scan > 0 && scan <= 0x7F &&
               uint.TryParse(p[3], out uint extended) && extended <= 1;
    }

    sealed class RemoteProcess : IDisposable
    {
        readonly int _pid;
        readonly IntPtr _process;
        IntPtr _remoteDll;
        bool _initialized;
        bool _unloaded;
        bool _initializationMayStillBeRunning;
        bool _shutdownMayStillBeRunning;
        bool _freeLibraryMayStillBeRunning;

        public RemoteProcess(int pid)
        {
            _pid = pid;
            _process = OpenProcess(ProcessCreateThread | ProcessQueryInformation |
                ProcessVmOperation | ProcessVmRead | ProcessVmWrite | Synchronize, false, pid);
            if (_process == IntPtr.Zero)
                throw Win32("OpenProcess");

            try
            {
                if (!IsWow64Process2(_process, out ushort processMachine, out ushort nativeMachine))
                    throw Win32("IsWow64Process2");
                ushort targetMachine = processMachine == MachineUnknown ? nativeMachine : processMachine;
                if (targetMachine != MachineI386)
                    throw new InvalidOperationException($"Target must be x86 (machine=0x{targetMachine:X4})");
            }
            catch
            {
                CloseHandle(_process);
                throw;
            }
        }

        public void LoadAndInitialize(string dllPath)
        {
            _remoteDllPathForExport = dllPath;
            byte[] path = Encoding.Unicode.GetBytes(dllPath + "\0");
            IntPtr remotePath = VirtualAllocEx(_process, IntPtr.Zero, (IntPtr)path.Length,
                MemCommitReserve, PageReadWrite);
            if (remotePath == IntPtr.Zero) throw Win32("VirtualAllocEx");
            bool remoteThreadMayReadPath = false;
            try
            {
                if (!WriteProcessMemory(_process, remotePath, path, (UIntPtr)path.Length, out UIntPtr written) ||
                    written.ToUInt64() != (ulong)path.Length)
                    throw Win32("WriteProcessMemory");

                IntPtr loadLibrary = GetRemoteSystemProc("kernelbase.dll", "LoadLibraryW");
                IntPtr thread = CreateRemoteThread(_process, IntPtr.Zero, IntPtr.Zero, loadLibrary, remotePath, 0, out _);
                if (thread == IntPtr.Zero) throw Win32("CreateRemoteThread(LoadLibraryW)");
                remoteThreadMayReadPath = true;
                uint module;
                try
                {
                    uint wait = WaitForSingleObject(thread, 10000);
                    if (wait != WaitObject0)
                        throw new TimeoutException($"LoadLibraryW remote thread wait returned 0x{wait:X8}; remote path retained");
                    remoteThreadMayReadPath = false;
                    if (!GetExitCodeThread(thread, out module))
                        throw Win32("GetExitCodeThread(LoadLibraryW)");
                }
                finally { CloseHandle(thread); }

                if (module == 0) throw new InvalidOperationException("Remote LoadLibraryW returned NULL");
                _remoteDll = FindRemoteModule(Path.GetFileName(dllPath));
            }
            finally
            {
                // A timed-out remote LoadLibraryW may still be reading this buffer.
                if (!remoteThreadMayReadPath)
                    VirtualFreeEx(_process, remotePath, IntPtr.Zero, MemRelease);
            }

            IntPtr localDll = LoadLibraryW(dllPath);
            if (localDll == IntPtr.Zero) throw Win32("LoadLibraryW(local)");
            try
            {
                IntPtr localInit = GetProcAddress(localDll, "DmoHookInitialize");
                if (localInit == IntPtr.Zero) throw Win32("GetProcAddress(DmoHookInitialize)");
                int rva = checked(localInit.ToInt32() - localDll.ToInt32());
                IntPtr remoteInit = new(unchecked(_remoteDll.ToInt32() + rva));
                _initializationMayStillBeRunning = true;
                uint result = CallRemote(remoteInit, IntPtr.Zero, "DmoHookInitialize");
                _initializationMayStillBeRunning = false;
                // Even a FALSE return may follow partial initialization. Always attempt
                // the exported shutdown path before considering the remote DLL unloadable.
                _initialized = true;
                if (result == 0) throw new InvalidOperationException("DmoHookInitialize returned FALSE");
            }
            finally { FreeLibrary(localDll); }
        }

        public void ShutdownAndUnload()
        {
            if (_unloaded || _remoteDll == IntPtr.Zero) return;
            if (_initializationMayStillBeRunning || _shutdownMayStillBeRunning || _freeLibraryMayStillBeRunning)
                throw new InvalidOperationException("A remote hook lifecycle call may still be executing; the DLL is deliberately kept loaded");

            if (_initialized)
            {
                IntPtr localDll = LoadLibraryW(_remoteDllPathForExport ?? throw new InvalidOperationException("Missing DLL path"));
                try
                {
                    IntPtr localShutdown = GetProcAddress(localDll, "DmoHookShutdown");
                    if (localShutdown == IntPtr.Zero) throw Win32("GetProcAddress(DmoHookShutdown)");
                    int rva = checked(localShutdown.ToInt32() - localDll.ToInt32());
                    IntPtr remoteShutdown = new(unchecked(_remoteDll.ToInt32() + rva));
                    _shutdownMayStillBeRunning = true;
                    uint result = CallRemote(remoteShutdown, IntPtr.Zero, "DmoHookShutdown");
                    _shutdownMayStillBeRunning = false;
                    if (result == 0)
                        throw new InvalidOperationException("DmoHookShutdown failed; DLL kept loaded to avoid unloading active hooks");
                    _initialized = false;
                }
                finally { FreeLibrary(localDll); }
            }

            IntPtr freeLibrary = GetRemoteSystemProc("kernelbase.dll", "FreeLibrary");
            _freeLibraryMayStillBeRunning = true;
            uint freed = CallRemote(freeLibrary, _remoteDll, "FreeLibrary");
            _freeLibraryMayStillBeRunning = false;
            if (freed == 0) throw new InvalidOperationException("Remote FreeLibrary returned FALSE");
            _remoteDll = IntPtr.Zero;
            _unloaded = true;
        }

        string? _remoteDllPathForExport;

        IntPtr GetRemoteSystemProc(string moduleName, string procName)
        {
            IntPtr localModule = GetModuleHandleW(moduleName);
            if (localModule == IntPtr.Zero) throw Win32("GetModuleHandleW(" + moduleName + ")");
            IntPtr localProc = GetProcAddress(localModule, procName);
            if (localProc == IntPtr.Zero) throw Win32("GetProcAddress(" + procName + ")");
            IntPtr remoteModule = FindRemoteModule(moduleName);
            int rva = checked(localProc.ToInt32() - localModule.ToInt32());
            return new IntPtr(unchecked(remoteModule.ToInt32() + rva));
        }

        IntPtr FindRemoteModule(string moduleName)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotModule | SnapshotModule32, (uint)_pid);
                if (snapshot == new IntPtr(-1)) throw Win32("CreateToolhelp32Snapshot");
                try
                {
                    var entry = new ModuleEntry { Size = (uint)Marshal.SizeOf<ModuleEntry>() };
                    if (Module32FirstW(snapshot, ref entry))
                    {
                        do
                        {
                            if (string.Equals(entry.Module, moduleName, StringComparison.OrdinalIgnoreCase))
                                return entry.BaseAddress;
                        } while (Module32NextW(snapshot, ref entry));
                    }
                }
                finally { CloseHandle(snapshot); }
                Thread.Sleep(100);
            }
            throw new InvalidOperationException("Remote module not found: " + moduleName);
        }

        uint CallRemote(IntPtr entry, IntPtr parameter, string operation)
        {
            IntPtr thread = CreateRemoteThread(_process, IntPtr.Zero, IntPtr.Zero, entry, parameter, 0, out _);
            if (thread == IntPtr.Zero) throw Win32("CreateRemoteThread(" + operation + ")");
            try
            {
                uint wait = WaitForSingleObject(thread, 10000);
                if (wait != WaitObject0)
                    throw new TimeoutException($"{operation} remote thread wait returned 0x{wait:X8}");
                if (!GetExitCodeThread(thread, out uint result))
                    throw Win32("GetExitCodeThread(" + operation + ")");
                return result;
            }
            finally { CloseHandle(thread); }
        }

        public void Dispose()
        {
            if (_remoteDll != IntPtr.Zero && !_unloaded)
            {
                try { ShutdownAndUnload(); } catch { /* Preserve a possibly active DLL rather than force-unloading it. */ }
            }
            CloseHandle(_process);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ModuleEntry
    {
        public uint Size;
        public uint ModuleId;
        public uint ProcessId;
        public uint GlobalUsage;
        public uint ProcessUsage;
        public IntPtr BaseAddress;
        public uint BaseSize;
        public IntPtr ModuleHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Module;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? ExePath;
    }

    static Exception Win32(string operation)
    {
        int error = Marshal.GetLastWin32Error();
        string message = new System.ComponentModel.Win32Exception(error).Message;
        string guidance = operation == "VirtualAllocEx" && error == 5
            ? " Windows denied remote-memory allocation although PROCESS_VM_OPERATION was requested. The target may enforce a process-protection policy. MacroSuite will stop here; it will not retry with elevated/debug privileges or bypass the target protection. Use an officially supported integration path if this process does not permit external hooks."
            : "";
        return new InvalidOperationException($"{operation} failed (Win32={error}: {message}).{guidance}");
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, IntPtr size, uint allocationType, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool VirtualFreeEx(IntPtr process, IntPtr address, IntPtr size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, IntPtr stackSize, IntPtr startAddress, IntPtr parameter, uint flags, out uint threadId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string fileName);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr GetModuleHandleW(string moduleName);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)] static extern IntPtr GetProcAddress(IntPtr module, string procName);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Module32FirstW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Module32FirstW(IntPtr snapshot, ref ModuleEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Module32NextW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Module32NextW(IntPtr snapshot, ref ModuleEntry entry);
}
