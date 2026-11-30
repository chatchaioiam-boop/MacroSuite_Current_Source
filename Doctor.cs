using System.IO;

namespace MacroSuite.App.Services;

public sealed record DoctorCheck(string Name, bool Pass, string Detail);

public static class Doctor
{
    public static IReadOnlyList<DoctorCheck> Run()
    {
        var r = new List<DoctorCheck>();
        r.Add(new("Windows build >= 19041", Environment.OSVersion.Version.Build >= 19041,
            Environment.OSVersion.Version.ToString()));
        r.Add(new("OS เป็น x64", Environment.Is64BitOperatingSystem, ""));
        r.Add(new("โปรเซสเป็น x64", Environment.Is64BitProcess, ""));
        r.Add(new("HookDll.dll มีอยู่",
            File.Exists(Path.Combine(AppContext.BaseDirectory, "hooks", "HookDll.dll")), ""));
        r.Add(new("D3D11.dll", File.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "d3d11.dll")), ""));
        r.Add(new("GraphicsCaptureSession รองรับ",
            Windows.Graphics.Capture.GraphicsCaptureSession.IsSupported(), ""));
        r.Add(new("รันแบบ Administrator", IsElevated(), ""));
        return r;
    }

    static bool IsElevated()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}