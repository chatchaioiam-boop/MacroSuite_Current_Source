$ErrorActionPreference = "Stop"
$Root = "C:\Users\User\MacroSuite"
$utf8 = New-Object System.Text.UTF8Encoding $false
Set-Location $Root

Write-Host "=== 1/5 patch source ===" -ForegroundColor Cyan

# ---- WindowsCaptureProvider.cs
[IO.File]::WriteAllText("$Root\src\MacroSuite.Capture.Windows\WindowsCaptureProvider.cs", @'
using System.Reflection;
using System.Runtime.InteropServices;
using MacroSuite.Capture.Abstractions;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace MacroSuite.Capture.Windows;

public sealed class WindowsCaptureProvider : ICaptureProvider
{
    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess { nint GetInterface(ref Guid iid); }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow([In] nint window, [In] ref Guid iid);
        nint CreateForMonitor([In] nint monitor, [In] ref Guid iid);
    }

    [DllImport("combase.dll")] static extern int RoGetActivationFactory(nint hstring, ref Guid iid, out nint factory);
    [DllImport("combase.dll")] static extern int WindowsCreateString(string src, int len, out nint hstring);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(nint hstring);
    [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint d3d);

    static void Hr(int hr, string what)
    { if (hr < 0) throw new InvalidOperationException(what + " failed: HRESULT 0x" + hr.ToString("X8")); }

    ID3D11Device? _device;
    ID3D11DeviceContext? _ctx;
    ID3D11Texture2D? _staging;
    IDirect3DDevice? _rtDevice;
    GraphicsCaptureItem? _item;
    Direct3D11CaptureFramePool? _pool;
    GraphicsCaptureSession? _session;
    ICaptureSink? _sink;
    ulong _frameId;
    bool _running;

    public CaptureBackend Backend => CaptureBackend.WindowsGraphicsCapture;
    public CaptureCapabilities Capabilities =>
        CaptureCapabilities.OccludedWindow | CaptureCapabilities.HardwareCursor |
        CaptureCapabilities.PerMonitorDpi | CaptureCapabilities.ZeroCopy |
        CaptureCapabilities.NoBorderArtifact;
    public bool IsRunning => _running;
    public event EventHandler<CaptureFault>? Faulted;

    public Task StartAsync(CaptureRequest request, ICaptureSink sink, CancellationToken ct)
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            Raise("WGC_UNSUPPORTED", "Windows Graphics Capture not supported on this machine", false);
            throw new PlatformNotSupportedException("WGC unsupported");
        }

        _sink = sink;

        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
        var hr = D3D11.D3D11CreateDevice(null, DriverType.Hardware,
            DeviceCreationFlags.BgraSupport, levels, out _device, out _, out _ctx);
        hr.CheckError();

        using (var dxgi = _device!.QueryInterface<IDXGIDevice>())
        {
            Hr(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint abi), "CreateDirect3D11DeviceFromDXGIDevice");
            _rtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(abi);
            Marshal.Release(abi);
        }

        _item = CreateItem(request.Hwnd);
        _item.Closed += OnItemClosed;

        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _rtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, _item.Size);
        _pool.FrameArrived += OnFrameArrived;

        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = request.IncludeCursor;
        TrySetNoBorder(_session);
        _session.StartCapture();

        _running = true;
        return Task.CompletedTask;
    }

    void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame is null || _ctx is null || _device is null) return;

        using var surface = frame.Surface;
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        var texIid = typeof(ID3D11Texture2D).GUID;
        nint texPtr = access.GetInterface(ref texIid);
        using var tex = new ID3D11Texture2D(texPtr);

        var desc = tex.Description;
        EnsureStaging(desc);

        _ctx.CopyResource(_staging!, tex);
        var map = _ctx.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var view = new FrameView(map.DataPointer, (int)desc.Width, (int)desc.Height,
                (int)map.RowPitch, DateTime.UtcNow.Ticks, ++_frameId);
            _sink?.OnFrame(in view);
        }
        finally { _ctx.Unmap(_staging!, 0); }
    }

    void EnsureStaging(Texture2DDescription d)
    {
        if (_staging is not null && _staging.Description.Width == d.Width && _staging.Description.Height == d.Height)
            return;
        _staging?.Dispose();
        _staging = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
        });
    }

    void OnItemClosed(GraphicsCaptureItem sender, object args) =>
        Raise("WGC_ITEM_CLOSED", "target window closed", false);

    // IsBorderRequired exists only from Windows 11 22000; TFM 19041 projection lacks it
    static readonly PropertyInfo? NoBorderProp =
        typeof(GraphicsCaptureSession).GetProperty("IsBorderRequired");

    static void TrySetNoBorder(GraphicsCaptureSession s)
    {
        if (NoBorderProp is null || !NoBorderProp.CanWrite) return;
        try { NoBorderProp.SetValue(s, false); } catch (Exception) { }
    }

    static GraphicsCaptureItem CreateItem(nint hwnd)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Hr(WindowsCreateString(cls, cls.Length, out nint hstr), "WindowsCreateString");
        var iid = typeof(IGraphicsCaptureItemInterop).GUID;
        try
        {
            Hr(RoGetActivationFactory(hstr, ref iid, out nint fac), "RoGetActivationFactory");
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(fac);
            var itemIid = typeof(GraphicsCaptureItem).GUID;
            nint itemPtr = interop.CreateForWindow(hwnd, ref itemIid);
            try { return GraphicsCaptureItem.FromAbi(itemPtr); }
            finally { Marshal.Release(itemPtr); Marshal.Release(fac); }
        }
        finally { WindowsDeleteString(hstr); }
    }

    void Raise(string code, string msg, bool rec) =>
        Faulted?.Invoke(this, new CaptureFault(Backend, code, msg, rec));

    public Task StopAsync()
    {
        _running = false;
        try { _session?.Dispose(); } catch { }
        try { _pool?.Dispose(); } catch { }
        if (_item is not null) _item.Closed -= OnItemClosed;
        _session = null; _pool = null; _item = null;
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _staging?.Dispose(); _ctx?.Dispose(); _device?.Dispose();
        _staging = null; _ctx = null; _device = null; _rtDevice = null;
    }
}
'@, $utf8)

# ---- DmoDiagProbe.cs
[IO.File]::WriteAllText("$Root\src\MacroSuite.Diagnostics\DmoDiagProbe.cs", @'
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

    [DllImport("ole32.dll")] static extern int CoCreateInstance(ref Guid clsid, nint outer, uint ctx, ref Guid iid, out nint ptr);
    [DllImport("user32.dll")] static extern bool IsProcessDPIAware();

    const uint WARP_VENDOR = 0x1414;

    public Task<IReadOnlyList<DiagFinding>> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var f = new List<DiagFinding>();

        var iid = Guid.Empty;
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
'@, $utf8)

# ---- DwmCapProbe.cs (bool/int compare fixes)
$dwm = [IO.File]::ReadAllText("$Root\src\MacroSuite.Diagnostics\DwmCapProbe.cs", [Text.Encoding]::UTF8)
$dwm = $dwm.Replace(
    'if (GetWindowDisplayAffinity(ctx.Hwnd, out uint aff) == 0 && aff != 0)',
    'if (GetWindowDisplayAffinity(ctx.Hwnd, out uint aff) && aff != 0)')
$dwm = $dwm.Replace(
    '&& GetWindowRect(ctx.Hwnd, out RECT raw) == 0)',
    '&& GetWindowRect(ctx.Hwnd, out RECT raw))')
[IO.File]::WriteAllText("$Root\src\MacroSuite.Diagnostics\DwmCapProbe.cs", $dwm, $utf8)

Write-Host "=== 2/5 patch csproj (skip hook build when asked) ===" -ForegroundColor Cyan
$csproj = [IO.File]::ReadAllText("$Root\src\MacroSuite.App\MacroSuite.App.csproj", [Text.Encoding]::UTF8)
$csproj = $csproj.Replace(
    '<Target Name="BuildHookDll" BeforeTargets="Build">',
    '<Target Name="BuildHookDll" BeforeTargets="Build" Condition="''$(SkipHookBuild)'' != ''true''">')
$csproj = $csproj.Replace(
    '<Copy SourceFiles="@(HookBin)" DestinationFolder="$(OutDir)hooks" SkipUnchangedFiles="true" />',
    '<Copy SourceFiles="@(HookBin)" DestinationFolder="$(OutDir)hooks" SkipUnchangedFiles="true" Condition="Exists(''..\MacroSuite.HookDll\x64\$(Configuration)\HookDll.dll'')" />')
[IO.File]::WriteAllText("$Root\src\MacroSuite.App\MacroSuite.App.csproj", $csproj, $utf8)

Write-Host "=== 3/5 locate MSBuild + Windows SDK ===" -ForegroundColor Cyan
$msbuild = $null
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
}
if (-not $msbuild) {
    $msbuild = Get-ChildItem "C:\Program Files\Microsoft Visual Studio" -Recurse -Filter MSBuild.exe -EA SilentlyContinue |
               Where-Object { $_.FullName -match '\\Bin\\MSBuild\.exe$' } | Select-Object -First 1 -ExpandProperty FullName
}
$haveKits = Test-Path "C:\Program Files (x86)\Windows Kits\10\Include"
$haveMsvc = Test-Path "C:\Program Files\Microsoft Visual Studio\18\*\VC\Tools\MSVC"

Write-Host ("MSBuild: " + $(if ($msbuild) { $msbuild } else { "NOT FOUND" }))
Write-Host ("Windows SDK: " + $(if ($haveKits) { "present" } else { "MISSING" }))
Write-Host ("MSVC tools: " + $(if ($haveMsvc) { "present" } else { "MISSING" }))

Write-Host "=== 4/5 build HookDll ===" -ForegroundColor Cyan
$hookBuilt = $false
if ($msbuild -and $haveKits -and $haveMsvc) {
    & $msbuild "$Root\src\MacroSuite.HookDll\HookDll.vcxproj" /p:Configuration=Release /p:Platform=x64 /v:m /nologo
    $hookBuilt = ($LASTEXITCODE -eq 0)
    Write-Host ("HookDll build: " + $(if ($hookBuilt) { "OK" } else { "FAILED" }))
} else {
    Write-Host "ข้าม HookDll (ขาด MSBuild/MSVC/Windows SDK) — แอปยังรันได้ แต่ injector จะใช้ไม่ได้" -ForegroundColor Yellow
}

Write-Host "=== 5/5 build App ===" -ForegroundColor Cyan
dotnet build "$Root\src\MacroSuite.App\MacroSuite.App.csproj" -c Release -p:Platform=x64 -p:SkipHookBuild=true
if ($LASTEXITCODE -ne 0) { Write-Host "build ล้มเหลว" -ForegroundColor Red; exit 1 }

$outDir = "$Root\src\MacroSuite.App\bin\x64\Release\net8.0-windows10.0.19041.0"
if ($hookBuilt) {
    $src = "$Root\src\MacroSuite.HookDll\x64\Release\HookDll.dll"
    if (Test-Path $src) {
        New-Item -ItemType Directory -Path "$outDir\hooks" -Force | Out-Null
        Copy-Item $src "$outDir\hooks\HookDll.dll" -Force
        Write-Host "คัดลอก HookDll.dll แล้ว" -ForegroundColor Green
    }
}

$exe = "$outDir\MacroSuite.exe"
Write-Host ""
if (Test-Path $exe) {
    Write-Host "เสร็จ: $exe" -ForegroundColor Green
    Write-Host "รันแบบ Administrator" -ForegroundColor Yellow
} else {
    Write-Host "ไม่พบ exe — ตรวจ bin" -ForegroundColor Yellow
}