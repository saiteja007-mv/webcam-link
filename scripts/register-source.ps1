# Installs and registers the iPhone Cam virtual camera source (IPhoneCam.Source.dll) for all 4 camera slots.
#   pwsh -File scripts\register-source.ps1                 # install from windows\publish\Source + register
#   pwsh -File scripts\register-source.ps1 -From <dir>     # install from another publish folder
#   pwsh -File scripts\register-source.ps1 -Unregister     # unregister + remove the installed files
#   -InstallDir <dir>: where the DLL lives (default Program Files\IPhoneCam\Source); the installer passes {app}\Source.
# Needs admin (HKLM + Program Files): asks for UAC itself. Safe to re-run.
# The Frame Server (LOCAL SERVICE) cannot load DLLs from a user profile, hence the copy to Program Files.
param(
    [string]$From,
    [switch]$Unregister,
    [string]$InstallDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $From) { $From = Join-Path $root 'windows\publish\Source' }
$From = [IO.Path]::GetFullPath($From)
if (-not $InstallDir) { $InstallDir = Join-Path $env:ProgramFiles 'IPhoneCam\Source' }
$installDir = [IO.Path]::GetFullPath($InstallDir)
$dll = Join-Path $installDir 'IPhoneCam.Source.dll'
$log = Join-Path $env:TEMP 'iphonecam-register-source.log'
$clsids = 0..3 | ForEach-Object { '{6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D0' + $_ + '}' }

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    # Re-run elevated with the same arguments; the elevated copy logs to $log, shown here afterwards.
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-From', "`"$From`"",
        '-InstallDir', "`"$installDir`"")
    if ($Unregister) { $argList += '-Unregister' }
    Write-Host 'Asking for admin (UAC) to register the virtual camera source...'
    Remove-Item $log -ErrorAction SilentlyContinue
    $p = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $argList -Verb RunAs -Wait -PassThru
    if (Test-Path $log) { Get-Content $log | Write-Host }
    exit $p.ExitCode
}

function Say($text) { Write-Host $text; Add-Content -Path $log -Value $text }
Set-Content -Path $log -Value "register-source.ps1 $(Get-Date -Format s) (elevated)"
$regsvr32 = Join-Path $env:WINDIR 'System32\regsvr32.exe'

function Test-Registered {
    foreach ($clsid in $clsids) {
        $key = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\$clsid\InprocServer32"
        if (-not (Test-Path $key)) { return $false }
        if ((Get-ItemProperty $key).'(default)' -ne $dll) { return $false }
    }
    return $true
}

# The Frame Server keeps the source DLL loaded: restart it (and its monitor) so the change takes effect.
# A stopped service loads the new DLL when it next starts; a missing one is skipped. Never fails the script.
function Restart-FrameServer {
    $done = @()
    foreach ($name in 'FrameServer', 'FrameServerMonitor') {
        $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
        if (-not $svc -or $svc.Status -eq 'Stopped') { continue }
        try { Restart-Service -Name $name -Force -ErrorAction Stop; $done += $name }
        catch { $done += "$name (restart failed: $($_.Exception.Message))" }
    }
    if ($done) { Say "restarted Frame Server services: $($done -join ', ')" }
    else { Say 'Frame Server not running: nothing to restart (it loads the new DLL when it starts)' }
}

try {
    if ($Unregister) {
        if (Test-Path $dll) {
            $p = Start-Process $regsvr32 -ArgumentList '/u', '/s', "`"$dll`"" -Wait -PassThru
            Say "regsvr32 /u $dll -> exit $($p.ExitCode)"
            if ($p.ExitCode -eq 0) { Restart-FrameServer }   # also frees the DLL so it can be deleted below
        }
        foreach ($clsid in $clsids) {   # also clears keys left by a DLL that is already gone
            $key = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\$clsid"
            if (Test-Path $key) { Remove-Item $key -Recurse; Say "removed HKLM\SOFTWARE\Classes\CLSID\$clsid" }
        }
        if (Test-Path $installDir) {
            Get-ChildItem $installDir -File | ForEach-Object {
                try { Remove-Item $_.FullName; Say "deleted $($_.FullName)" }
                catch { Say "in use, left in place (gone after a reboot or Frame Server restart): $($_.FullName)" }
            }
        }
        Say 'OK: camera source unregistered.'
        exit 0
    }

    $srcDll = Join-Path $From 'IPhoneCam.Source.dll'
    if (-not (Test-Path $srcDll)) { throw "not found: $srcDll (run scripts\build-windows.ps1 first)" }

    New-Item -ItemType Directory -Force $installDir | Out-Null
    # LOCAL SERVICE (S-1-5-19) runs the Frame Server: make read/execute explicit, inherited by the files.
    & icacls $installDir /grant '*S-1-5-19:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed on $installDir" }

    foreach ($name in 'IPhoneCam.Source.dll', 'LICENSE-VCamNetSample.txt') {
        $src = Join-Path $From $name
        $dst = Join-Path $installDir $name
        if (-not (Test-Path $src)) { continue }
        if ((Test-Path $dst) -and (Get-FileHash $src).Hash -eq (Get-FileHash $dst).Hash) { Say "up to date: $dst"; continue }
        try {
            Copy-Item $src $dst -Force
        }
        catch {
            # A running Frame Server keeps the old DLL loaded: it can be renamed, not overwritten.
            $old = "$dst.old-$(Get-Date -Format yyyyMMddHHmmss)"
            Rename-Item $dst $old
            Copy-Item $src $dst -Force
            Say "old copy in use, renamed to $old (the Frame Server picks up the new one when it restarts)"
        }
        Say "copied $src -> $dst"
    }
    Get-ChildItem $installDir -Filter '*.old-*' -File | ForEach-Object { Remove-Item $_.FullName -ErrorAction SilentlyContinue }

    $p = Start-Process $regsvr32 -ArgumentList '/s', "`"$dll`"" -Wait -PassThru
    Say "regsvr32 $dll -> exit $($p.ExitCode)"
    if ($p.ExitCode -ne 0) { throw "regsvr32 failed with exit code $($p.ExitCode)" }
    if (-not (Test-Registered)) { throw 'registration check failed: CLSID keys missing or pointing elsewhere' }
    Restart-FrameServer
    Say "OK: slots 0-3 registered ($($clsids[0]) .. $($clsids[3])) -> $dll"
    exit 0
}
catch {
    Say "FAILED: $($_.Exception.Message)"
    exit 1
}
