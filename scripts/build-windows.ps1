# Builds, tests and publishes the Windows side of iPhone Cam.
#   pwsh -File scripts\build-windows.ps1            # test + publish
#   pwsh -File scripts\build-windows.ps1 -NoTest    # publish only
# Output: windows\publish\Source (virtual camera DLL, NativeAOT) and windows\publish\Tray (tray app).
param([switch]$NoTest)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$win = Join-Path $root 'windows'
# NativeAOT's link step calls vswhere.exe, which is not on PATH by default.
$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if (Test-Path $vsInstaller) { $env:Path = "$vsInstaller;$env:Path" }

if (-not $NoTest) {
    Get-ChildItem (Join-Path $win 'tests') -Filter *.csproj -Recurse | ForEach-Object {
        Write-Host "== test $($_.BaseName)"
        dotnet test $_.FullName --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "tests failed: $($_.BaseName)" }
    }
}

Write-Host '== publish virtual camera source (NativeAOT)'
dotnet publish (Join-Path $win 'src\IPhoneCam.Source\IPhoneCam.Source.csproj') -c Release -r win-x64 -p:Platform=x64 `
    -o (Join-Path $win 'publish\Source') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'source publish failed' }

Write-Host '== publish tray app'
dotnet publish (Join-Path $win 'src\IPhoneCam.Tray\IPhoneCam.Tray.csproj') -c Release -r win-x64 --self-contained false `
    -o (Join-Path $win 'publish\Tray') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'tray publish failed' }

foreach ($tool in 'PhoneSim', 'VCamCheck', 'SourceHarness') {
    $proj = Join-Path $win "tools\$tool\$tool.csproj"
    if (Test-Path $proj) {
        dotnet publish $proj -c Release -r win-x64 --self-contained false -o (Join-Path $win "publish\$tool") --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "$tool publish failed" }
    }
}
Write-Host "OK: $(Join-Path $win 'publish')"
