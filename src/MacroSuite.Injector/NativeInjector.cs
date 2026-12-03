using System.Runtime.InteropServices;
using System.Text;

namespace MacroSuite.Injector;

public sealed record InjectResult(bool Ok, string Detail, int Pid, bool IsWow64);

public static class NativeInjector
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint VirtualAllocEx(nint process, nint address, nint size, uint allocationType, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool VirtualFreeEx(nint process, nint address, nint size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(nint process, nint address, byte[] buffer, nint size, out nint written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint CreateRemoteThread(nint process, nint attributes, nint stackSize, nint startAddress, nint parameter, uint flags, out uint threadId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeThread(nint thread, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GetModuleHandleW(string moduleName);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)] static extern nint GetProcAddress(nint module, string procName);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsWow64Process2(nint process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("user32.dll", SetLastError = true)] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    const uint PROCESS_CREATE_THREAD = 0x0002;
    const uint PROCESS_QUERY_INFORMATION = 0x0400;
    const uint PROCESS_VM_OPERATION = 0x0008;
    const uint PROCESS_VM_READ = 0x0010;
    const uint PROCESS_VM_WRITE = 0x0020;
    const uint SYNCHRONIZE = 0x00100000;
    const uint PROCESS_REQUIRED = PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION |
        PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | SYNCHRONIZE;

    const uint MEM_COMMIT_RESERVE = 0x3000;
    const uint PAGE_READWRITE = 0x04;
    const uint MEM_RELEASE = 0x8000;
    const uint WAIT_OBJECT_0 = 0x00000000;
    const uint WAIT_TIMEOUT = 0x00000102;
    const ushort IMAGE_FILE_MACHINE_UNKNOWN = 0x0000;
    const ushort IMAGE_FILE_MACHINE_I386 = 0x014c;
    const ushort IMAGE_FILE_MACHINE_AMD64 = 0x8664;
    const ushort IMAGE_FILE_MACHINE_ARM64 = 0xAA64;

    public static InjectResult InjectIntoWindow(nint hwnd, string dllPath)
    {
        if (hwnd == 0) return new(false, "HWND เป็นศูนย์", 0, false);
        uint threadId = GetWindowThreadProcessId(hwnd, out uint pid);
        if (threadId == 0 || pid == 0 || pid > int.MaxValue)
            return new(false, "ไม่สามารถอ่าน PID จาก HWND ได้", 0, false);
        return Inject((int)pid, dllPath);
    }

    public static InjectResult Inject(int pid, string dllPath)
    {
        if (pid <= 0) return new(false, "PID ไม่ถูกต้อง", pid, false);
        if (string.IsNullOrWhiteSpace(dllPath))
            return new(false, "ไม่ได้ระบุ DLL path", pid, false);

        string fullPath;
        try { fullPath = Path.GetFullPath(dllPath); }
        catch (Exception ex) { return new(false, "DLL path ไม่ถูกต้อง: " + ex.Message, pid, false); }
        if (!File.Exists(fullPath)) return new(false, "ไม่พบไฟล์ DLL: " + fullPath, pid, false);

        nint process = OpenProcess(PROCESS_REQUIRED, false, pid);
        if (process == 0)
            return new(false, $"OpenProcess ล้มเหลว (Win32={Marshal.GetLastWin32Error()})", pid, false);

        try
        {
            if (!IsWow64Process2(process, out ushort processMachine, out ushort nativeMachine))
                return new(false, $"IsWow64Process2 ล้มเหลว (Win32={Marshal.GetLastWin32Error()})", pid, false);

            ushort targetMachine = processMachine == IMAGE_FILE_MACHINE_UNKNOWN
                ? nativeMachine : processMachine;
            ushort controllerMachine = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X86 => IMAGE_FILE_MACHINE_I386,
                Architecture.X64 => IMAGE_FILE_MACHINE_AMD64,
                Architecture.Arm64 => IMAGE_FILE_MACHINE_ARM64,
                _ => (ushort)0
            };

            bool targetIsWow64 = processMachine != IMAGE_FILE_MACHINE_UNKNOWN;
            if (controllerMachine != IMAGE_FILE_MACHINE_AMD64)
                return new(false, "HookDll ปัจจุบัน build สำหรับ x64 เท่านั้น; controller ต้องเป็น x64", pid, targetIsWow64);
            if (targetMachine != controllerMachine)
            {
                return new(false,
                    $"Architecture ไม่ตรงกัน: controller=0x{controllerMachine:X4}, target=0x{targetMachine:X4}; ต้องใช้ helper และ DLL ที่ตรงกับ target",
                    pid, targetIsWow64);
            }

            byte[] pathBytes = Encoding.Unicode.GetBytes(fullPath + "\0");
            nint remotePath = VirtualAllocEx(process, 0, (nint)pathBytes.Length,
                MEM_COMMIT_RESERVE, PAGE_READWRITE);
            if (remotePath == 0)
                return new(false, $"VirtualAllocEx ล้มเหลว (Win32={Marshal.GetLastWin32Error()})", pid, targetIsWow64);

            bool safeToFreeRemotePath = true;
            try
            {
                if (!WriteProcessMemory(process, remotePath, pathBytes, (nint)pathBytes.Length, out nint written) ||
                    written.ToInt64() != pathBytes.Length)
                {
                    return new(false, $"WriteProcessMemory เขียนข้อมูลไม่ครบ (Win32={Marshal.GetLastWin32Error()}, bytes={written})",
                        pid, targetIsWow64);
                }

                nint kernel32 = GetModuleHandleW("kernel32.dll");
                nint loadLibrary = kernel32 == 0 ? 0 : GetProcAddress(kernel32, "LoadLibraryW");
                if (loadLibrary == 0)
                    return new(false, $"หา LoadLibraryW ไม่พบ (Win32={Marshal.GetLastWin32Error()})", pid, targetIsWow64);

                nint thread = CreateRemoteThread(process, 0, 0, loadLibrary, remotePath, 0, out _);
                if (thread == 0)
                    return new(false, $"CreateRemoteThread ล้มเหลว (Win32={Marshal.GetLastWin32Error()})", pid, targetIsWow64);

                try
                {
                    uint wait = WaitForSingleObject(thread, 10000);
                    if (wait == WAIT_TIMEOUT)
                    {
                        // The remote thread may still be reading this string. Do not free it.
                        safeToFreeRemotePath = false;
                        return new(false, "หมดเวลารอ LoadLibraryW; คง remote path ไว้เพื่อไม่ให้ thread อ่านหน่วยความจำที่ถูกคืนแล้ว",
                            pid, targetIsWow64);
                    }
                    if (wait != WAIT_OBJECT_0)
                        return new(false, $"WaitForSingleObject ล้มเหลว (result=0x{wait:X8}, Win32={Marshal.GetLastWin32Error()})",
                            pid, targetIsWow64);
                    if (!GetExitCodeThread(thread, out uint exitCode))
                        return new(false, $"GetExitCodeThread ล้มเหลว (Win32={Marshal.GetLastWin32Error()})",
                            pid, targetIsWow64);
                    if (exitCode == 0)
                        return new(false, "LoadLibraryW คืนค่า 0 — โหลด DLL ไม่สำเร็จ", pid, targetIsWow64);

                    return new(true,
                        "LoadLibraryW thread จบด้วยค่า non-zero; ยังไม่ได้ยืนยันการติดตั้ง MsHook_Install หรือการเชื่อม Named Pipe",
                        pid, targetIsWow64);
                }
                finally { CloseHandle(thread); }
            }
            finally
            {
                if (safeToFreeRemotePath)
                    VirtualFreeEx(process, remotePath, 0, MEM_RELEASE);
            }
        }
        finally { CloseHandle(process); }
    }
}
