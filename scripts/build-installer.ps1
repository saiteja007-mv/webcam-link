# Builds the Windows installer: dist\<Product>-Setup-<version>-x64.exe and a .sha256 file next to it.
#   pwsh -File scripts\build-installer.ps1
#   pwsh -File scripts\build-installer.ps1 -Iscc <path to ISCC.exe>
# The version comes from <Version> in windows\src\IPhoneCam.Tray\IPhoneCam.Tray.csproj; the product name, publisher
# and AppId from the #define block at the top of installer\setup.iss.
# Publishes into dist\stage only, never into windows\publish (a running tray may live there). Needs no admin.
param([string]$Iscc)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$win = Join-Path $root 'windows'
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
$trayProj = Join-Path $win 'src\IPhoneCam.Tray\IPhoneCam.Tray.csproj'

if (-not $Iscc) {
    $Iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Iscc -or -not (Test-Path $Iscc)) { throw 'ISCC.exe not found: install Inno Setup 6 or pass -Iscc <path>' }
# NativeAOT's link step calls vswhere.exe, which is not on PATH by default.
$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if (Test-Path $vsInstaller) { $env:Path = "$vsInstaller;$env:Path" }

$version = "$(dotnet msbuild $trayProj -getProperty:Version -nologo)".Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "unexpected <Version> in $trayProj : '$version'" }
Write-Host "== version $version"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

Write-Host '== publish virtual camera source (NativeAOT)'
dotnet publish (Join-Path $win 'src\IPhoneCam.Source\IPhoneCam.Source.csproj') -c Release -r win-x64 -p:Platform=x64 `
    -o (Join-Path $stage 'source') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'source publish failed' }

Write-Host '== publish tray app (self-contained: no .NET install needed)'
dotnet publish $trayProj -c Release -r win-x64 --self-contained true -p:SatelliteResourceLanguages=en `
    -o (Join-Path $stage 'app') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'tray publish failed' }

# The bundled .NET runtime's own third-party notices, from the runtime pack the publish used.
$rc = Get-Content (Join-Path $stage 'app\IPhoneCam.Tray.runtimeconfig.json') -Raw | ConvertFrom-Json
$netVersion = ($rc.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App').version
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$notices = Join-Path $packages "microsoft.netcore.app.runtime.win-x64\$netVersion\THIRD-PARTY-NOTICES.TXT"
if (-not (Test-Path $notices)) { throw "not found: $notices" }
Copy-Item $notices (Join-Path $stage 'app\dotnet-THIRD-PARTY-NOTICES.txt')

$appBytes = (Get-ChildItem (Join-Path $stage 'app') -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ("== app folder {0:N1} MB, .NET {1}" -f ($appBytes / 1MB), $netVersion)

Write-Host '== compile installer'
$isccLog = Join-Path $dist 'iscc.log' # lists every file packed ("Compressing: ...")
& $Iscc "/DAppVersion=$version" "/DStageDir=$stage" (Join-Path $root 'installer\setup.iss') *> $isccLog
if ($LASTEXITCODE -ne 0) { Get-Content $isccLog -Tail 20; throw "ISCC failed ($LASTEXITCODE), log: $isccLog" }
Write-Host "== packed $((Select-String -Path $isccLog -Pattern '^\s*Compressing:').Count) files (list: $isccLog)"

$exe = Get-ChildItem $dist -Filter "*-Setup-$version-x64.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$hash = (Get-FileHash $exe.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$($exe.FullName).sha256" -Value "$hash *$($exe.Name)" -Encoding ascii
Write-Host ("OK: {0} ({1:N1} MB)" -f $exe.FullName, ($exe.Length / 1MB))
Write-Host "SHA-256: $hash"
