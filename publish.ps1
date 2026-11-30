param([string]$Out = ".\dist")
$ErrorActionPreference = "Stop"
dotnet publish src\MacroSuite.App\MacroSuite.App.csproj -c Release -r win-x64 `
  --self-contained false -p:Platform=x64 -o $Out
New-Item -ItemType Directory -Path "$Out\hooks" -Force | Out-Null
Copy-Item src\MacroSuite.HookDll\x64\Release\HookDll.dll "$Out\hooks\" -Force
Write-Host "`n=== Doctor ==="
$checks = @{
  "OS >= Win10 2004" = ([Environment]::OSVersion.Version.Build -ge 19041)
  "x64 OS"           = [Environment]::Is64BitOperatingSystem
  "HookDll present"  = (Test-Path "$Out\hooks\HookDll.dll")
  "D3D11.dll"        = (Test-Path "$env:SystemRoot\System32\d3d11.dll")
  "DWM running"      = [bool](Get-Process dwm -EA SilentlyContinue)
}
$checks.GetEnumerator() | ForEach-Object { "{0,-20} {1}" -f $_.Key, $(if ($_.Value) {"PASS"} else {"FAIL"}) }