using System.Runtime.InteropServices;
using System.Text;

namespace MacroSuite.Injector;

public sealed record InjectResult(bool Ok, string Detail, int Pid, bool IsWow64);

public static class NativeInjector
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint OpenProcess(uint a, bool i, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint VirtualAllocEx(nint p, nint addr, nint size, uint t, uint prot);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool VirtualFreeEx(nint p, nint addr, nint size, uint t);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(nint p, nint addr, byte[] buf, nint size, out nint written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint CreateRemoteThread(nint p, nint attr, nint stack, nint start, nint param, uint flags, out uint tid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeThread(nint h, out uint code);
    [DllImport("kernel32.dll")] static extern nint GetModuleHandle(string name);
    [DllImport("kernel32.dll")] static extern nint GetProcAddress(nint mod, string name);
    [DllImport("kernel32.dll")] static extern bool IsWow64Process(nint p, out bool wow);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);

    const uint PROCESS_ALL = 0x1F0FFF, MEM_COMMIT_RESERVE = 0x3000, PAGE_RW = 0x04, MEM_RELEASE = 0x8000;

    public static InjectResult InjectIntoWindow(nint hwnd, string dllPath)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return Inject((int)pid, dllPath);
    }

    public static InjectResult Inject(int pid, string dllPath)
    {
        if (!File.Exists(dllPath)) return new(false, "ไม่พบไฟล์ DLL", pid, false);

        nint proc = OpenProcess(PROCESS_ALL, false, pid);
        if (proc == 0) return new(false, "OpenProcess ถูกปฏิเสธ — รันแบบ Administrator", pid, false);

        try
        {
            IsWow64Process(proc, out bool wow);
            if (wow != Environment.Is64BitProcess)
                return new(false, "bitness ไม่ตรงกัน (x64 controller ต้องยิงเข้า x64 target)", pid, wow);

            byte[] bytes = Encoding.Unicode.GetBytes(dllPath + "\0");
            nint remote = VirtualAllocEx(proc, 0, bytes.Length, MEM_COMMIT_RESERVE, PAGE_RW);
            if (remote == 0) return new(false, "VirtualAllocEx ล้มเหลว", pid, wow);

            try
            {
                if (!WriteProcessMemory(proc, remote, bytes, bytes.Length, out _))
                    return new(false, "WriteProcessMemory ล้มเหลว", pid, wow);

                nint loadLib = GetProcAddress(GetModuleHandle("kernel32.dll"), "LoadLibraryW");
                nint thread = CreateRemoteThread(proc, 0, 0, loadLib, remote, 0, out _);
                if (thread == 0) return new(false, "CreateRemoteThread ล้มเหลว", pid, wow);

                try
                {
                    WaitForSingleObject(thread, 5000);
                    GetExitCodeThread(thread, out uint code);
                    return code == 0
                        ? new(false, "LoadLibrary คืน 0 — DLL ถูกบล็อกหรือ dependency ขาด", pid, wow)
                        : new(true, $"inject สำเร็จ, base=0x{code:X}", pid, wow);
                }
                finally { CloseHandle(thread); }
            }
            finally { VirtualFreeEx(proc, remote, 0, MEM_RELEASE); }
        }
        finally { CloseHandle(proc); }
    }
}