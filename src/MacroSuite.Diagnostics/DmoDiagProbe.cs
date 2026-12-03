using System.Runtime.InteropServices;
using MacroSuite.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MacroSuite.Diagnostics;

public sealed class DmoDiagProbe : IDiagnosticProbe
{
    public string Name => "DmoDiag";

    static Guid CLSID_DMOWrapperFilter = new("94297043-BD82-4DFD-B0DE-8177739C6D20");
    static Guid CLSID_FilterGraph = new("E436EBB3-524F-11CE-9F53-0020AF0BA770");
    static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");

    [DllImport("ole32.dll")] static extern int CoCreateInstance(ref Guid clsid, nint outer, uint ctx, ref Guid iid, out nint ptr);
    [DllImport("user32.dll")] static extern bool IsProcessDPIAware();

    const uint WARP_VENDOR = 0x1414;

    public Task<IReadOnlyList<DiagFinding>> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var f = new List<DiagFinding>();

        var iid = IID_IUnknown;
        var c1 = CLSID_DMOWrapperFilter;
        if (CoCreateInstance(ref c1, 0, 1, ref iid, out nint dmo) == 0)
        {
            Marshal.Release(dmo);
            f.Add(new("DMO_OK", DiagSeverity.Info, "DMO wrapper filter available", null));
        }
        else f.Add(new("DMO_MISSING", DiagSeverity.Info,
            "cannot create DMO wrapper", "does not affect WGC; affects DirectShow path only"));

        var c2 = CLSID_FilterGraph;
        if (CoCreateInstance(ref c2, 0, 1, ref iid, out nint fg) == 0)
        { Marshal.Release(fg); }
        else f.Add(new("DMO_NO_FILTERGRAPH", DiagSeverity.Warning,
            "cannot create FilterGraph", "DirectShow may be stripped from this machine"));

        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            int adapters = 0;
            for (uint i = 0; factory.EnumAdapters1(i, out var a).Success; i++)
            {
                adapters++;
                var d = a.Description;
                if (d.VendorId == WARP_VENDOR)
                    f.Add(new("DMO_WARP_ADAPTER", DiagSeverity.Warning,
                        "adapter " + i + " is WARP (software)", "WGC will be slow and may produce wrong colors"));
                a.Dispose();
                if (i > 4) break;
            }
            if (adapters == 0)
                f.Add(new("DMO_NO_ADAPTER", DiagSeverity.Blocker, "no DXGI adapter found", "check GPU driver"));
        }
        catch (Exception e)
        {
            f.Add(new("DMO_DXGI_FAIL", DiagSeverity.Blocker, "DXGI unavailable: " + e.Message, "reinstall GPU driver"));
        }

        try
        {
            var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
            var r = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
                out ID3D11Device dev, out _, out ID3D11DeviceContext c);
            if (r.Success)
            {
                var fl = dev.FeatureLevel;
                dev.Dispose(); c.Dispose();
                f.Add(new("DMO_D3D_OK", DiagSeverity.Info, "D3D11 device OK (feature level " + fl + ")", null));
                if (fl < FeatureLevel.Level_10_0)
                    f.Add(new("DMO_FL_LOW", DiagSeverity.Blocker, "feature level below 10_0", "WGC unusable"));
            }
            else
                f.Add(new("DMO_D3D_FAIL", DiagSeverity.Blocker, "D3D11CreateDevice failed: " + r.Description, null));
        }
        catch (Exception e)
        {
            f.Add(new("DMO_D3D_EX", DiagSeverity.Blocker, e.Message, null));
        }

        if (!IsProcessDPIAware())
            f.Add(new("DMO_NOT_DPI_AWARE", DiagSeverity.Warning,
                "process is not DPI aware", "coordinates will be wrong above 100% scaling"));

        return Task.FromResult<IReadOnlyList<DiagFinding>>(f);
    }
}