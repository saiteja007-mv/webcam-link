# One-time PC setup for iPhone Cam. Safe to re-run: every step checks first and skips what is done.
#   pwsh -File D:\Projects\iphone-cam\scripts\setup-pc.ps1
# Steps (UAC prompts are marked):
#   1. Build + publish the Windows side (scripts\build-windows.ps1).
#   2. Register the "iPhone Cam" virtual camera source          [UAC]
#   3. Install VB-CABLE for the iPhone mic (download from vb-audio.com)  [UAC, then reboot]
#   4. Check the USB route.
#   5. Start the tray app.
param([switch]$SkipBuild, [switch]$SkipVbCable, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'windows\publish'

function Step($n, $text) { Write-Host "`n[$n] $text" -ForegroundColor Cyan }

Step 1 'Build and publish'
$trayExe = Join-Path $publish 'Tray\IPhoneCam.Tray.exe'
if ($SkipBuild -and (Test-Path $trayExe)) { Write-Host 'skipped (-SkipBuild)' }
else {
    # A running tray (autostart) locks its exe and the publish would fail: ask it to quit first.
    $running = Get-Process -Name IPhoneCam.Tray -ErrorAction SilentlyContinue
    if ($running -and (Test-Path $trayExe)) {
        Write-Host 'closing the running tray app...'
        Start-Process $trayExe -ArgumentList '--quit' -Wait
        $running | ForEach-Object { $_.WaitForExit(10000) | Out-Null }
    }
    & (Join-Path $PSScriptRoot 'build-windows.ps1')
}

Step 2 'Virtual camera source'
$clsid = '{6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D00}'
$registered = Test-Path "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\$clsid\InprocServer32"
$installedDll = Join-Path $env:ProgramFiles 'IPhoneCam\Source\IPhoneCam.Source.dll'
$fresh = (Test-Path $installedDll) -and
    ((Get-FileHash $installedDll).Hash -eq (Get-FileHash (Join-Path $publish 'Source\IPhoneCam.Source.dll')).Hash)
if ($registered -and $fresh) { Write-Host 'already registered and up to date' }
else {
    Write-Host 'registering (approve the UAC prompt)...'
    & (Join-Path $PSScriptRoot 'register-source.ps1')
}

Step 3 'VB-CABLE (iPhone mic as a Windows microphone)'
$cable = Get-PnpDevice -Class AudioEndpoint -ErrorAction SilentlyContinue | Where-Object FriendlyName -match 'CABLE Input'
if ($cable) { Write-Host "already installed: $($cable[0].FriendlyName)" }
elseif ($SkipVbCable) { Write-Host 'skipped (-SkipVbCable): the iPhone mic stays off until VB-CABLE is installed' }
else {
    $dir = Join-Path $env:TEMP 'iphonecam-setup\vbcable'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $zip = Join-Path $dir 'VBCABLE_Driver_Pack46.zip'
    if (-not (Test-Path $zip)) {
        Write-Host 'downloading VBCABLE_Driver_Pack46.zip (about 1.3 MB) from download.vb-audio.com ...'
        Invoke-WebRequest 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip' -OutFile $zip
    }
    Expand-Archive $zip -DestinationPath $dir -Force
    $setup = Join-Path $dir 'VBCABLE_Setup_x64.exe'
    $sig = Get-AuthenticodeSignature $setup
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Burel|VB-Audio') {
        throw "VB-CABLE setup signature is not valid ($($sig.Status), $($sig.SignerCertificate.Subject)); not running it"
    }
    Write-Host "signature OK ($($sig.SignerCertificate.Subject)). Installing (approve the UAC prompt)..."
    Start-Process $setup -ArgumentList '-i', '-h' -Verb RunAs -Wait
    Write-Host 'VB-CABLE installed. Reboot once before using the iPhone mic.' -ForegroundColor Yellow
}

Step 4 'USB route'
$apple = Test-NetConnection 127.0.0.1 -Port 27015 -WarningAction SilentlyContinue -InformationLevel Quiet
if ($apple) { Write-Host 'Apple Mobile Device Service is running: USB works natively.' }
else {
    Write-Host 'Apple Mobile Device Service is not running (port 27015 closed).'
    Write-Host 'USB through WSL instead: keep the phone attached to WSL (usbipd attach --wsl --busid <id> --auto-attach)'
    Write-Host 'and turn on "USB through WSL" in the tray app settings (it starts scripts\wsl-usbmux-forward.py).'
    Write-Host 'Wi-Fi works either way.'
}

Step 5 'Tray app'
if ($NoStart) { Write-Host 'not started (-NoStart)' }
elseif (Get-Process -Name IPhoneCam.Tray -ErrorAction SilentlyContinue) { Write-Host 'already running' }
else { Start-Process (Join-Path $publish 'Tray\IPhoneCam.Tray.exe'); Write-Host 'started' }
