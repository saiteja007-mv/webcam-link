# USB

USB is preferred over Wi-Fi whenever a phone is reachable both ways. The tray re-checks every 2 s, so plugging in or pulling the cable switches routes within about 3 s.

| Route kind | Phone | Path |
|---|---|---|
| `usb` | iPhone | Apple's usbmux daemon on `127.0.0.1:27015` |
| `usb-wsl` | iPhone | usbmuxd inside WSL, forwarded to `127.0.0.1:27016` (developers only) |
| `usb-adb` | Android | `adb forward tcp:0 tcp:41890` to `127.0.0.1:<port>` |
| `wifi` | both | Bonjour `_iphonecam._tcp`, or a typed IP |

## iPhone: what the user installs

One of these, nothing else (no drivers by hand, no admin for our app):

1. **Apple Devices** from the Microsoft Store (`winget install 9NP83LWLPZ9K --source msstore`), or
2. **iTunes** from apple.com (not the Store build).

Either one installs Apple's USB driver and the usbmux daemon. Then: plug in, unlock the phone, tap **Trust**.

### How we found out it works this way (measured on this PC, Windows 11, Apple Devices 1.1792)

- Store "Apple Devices" has **no Windows service**. `Get-Service` shows nothing Apple. Its package contains `AppleMobileDeviceProcess.exe`, started by `AppleMobileDeviceLauncher.exe` (a startup task) or by opening the Apple Devices app.
- With the app open, `127.0.0.1:27015` listens, owned by `...\WindowsApps\AppleInc.AppleDevices_...\AppleMobileDeviceProcess.exe`. With nothing open the port is closed.
- It speaks exactly the classic usbmux protocol (16-byte little-endian header + XML plist). `ListDevices` returned the plugged-in iPhone; `Connect` to the phone reached the phone (answer "connection refused", result 3, because our app was not running on the phone at that moment). **Our `UsbmuxClient` works unchanged; no named pipe or other transport exists or is needed.**
- iTunes' real service (`Apple Mobile Device Service`, `AppleMobileDeviceService.exe`) listens on the same port with the same protocol. This is what libimobiledevice, pymobiledevice3 and netmuxd on Windows expect.
- The device only appears in the daemon's list while the phone is unlocked and trusted.

### How the app handles it

- `RouteSelector` asks `127.0.0.1:27015` (and `27016`) for devices every 2 s. Connection refused is treated as "no iPhone", never an error.
- `AppleMux.EnsureRunningAsync` (called once by the tray at start): if 27015 is closed **and** the Store app is installed **and** an Apple USB device (VID 05AC) is plugged in, it opens the Apple Devices app (`shell:AppsFolder\AppleInc.AppleDevices_nzyj5cx40ttqa!App`) so the daemon starts. It never starts or changes a Windows service (needs admin) and does not launch anything when no Apple device is connected.
- `AppleMux.Check().Hint` gives the one sentence to show the user: install Apple Devices / open the Apple Devices app / start "Apple Mobile Device Service".
- To have the daemon at every login, enable **Apple Devices** under Settings > Apps > Startup.

### The usbipd bind does not hide the phone

Probed here: the iPhone (busid 1-6) was `Shared` in usbipd and Windows still had Apple's driver on it (`Apple Mobile Device USB Composite Device`, `oem28.inf`, status OK) and the daemon listed it. `bind` alone is harmless to Windows; the "Device in error state" on `usbipd attach --wsl` is the UsbDk warning (needs `bind --force`) and is a WSL-only matter. **Attaching** a bound device to WSL does take it away from Windows (the daemon then loses it, and so does the tray). For a normal user nothing here applies. For developers using WSL:

```powershell
usbipd unbind --busid <id>      # give the phone back to Windows (admin)
usbipd detach --busid <id>      # if it is currently attached to WSL
```

### Troubleshooting (iPhone)

| Symptom | Check / fix |
|---|---|
| Tray shows Wi-Fi only | `Test-NetConnection 127.0.0.1 -Port 27015`. False: open **Apple Devices** once (or install it / iTunes). |
| Port open, no device | Unlock the phone and tap **Trust**; try another cable (charge-only cables look fine but carry no data). |
| `usbmuxd refused Connect ... result 3` | The Webcam Link app is not open on the phone. Open it. |
| Result 2 / device vanishes | The phone locked or the cable moved; replug. |
| Works for developers, not on a clean PC | The dev PC had iTunes or Apple Devices; the clean one does not. |
| Phone attached to WSL | `usbipd detach --busid <id>` |

Diagnostic tool: `windows\tools\MdnsProbe\bin\...\MdnsProbe.exe usb` prints daemon status, the device list and a probe through the USB tunnel.

## Android: adb

Android phones are reached through `adb`, with the iPhone Cam Android app listening on port 41890 like the iOS one.

Lookup order for `adb.exe`: `adb\adb.exe` next to the tray exe, then `PATH`, then `%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe`. With none found there simply are no Android routes.

Every 2 s: `adb devices -l`. For each **authorized** device (`device` state) the tray runs `adb -s <serial> forward tcp:0 tcp:41890` once (adb picks the port), keeps it while the device stays, checks it still exists via `adb forward --list`, and probes the app with the same HelloPhone exchange used for iPhones. So an expected phone id is honoured and a phone without our app is not offered. Forwards we created are removed with `adb -s <serial> forward --remove tcp:<port>` when the last watcher ends and at process exit. We never run `adb kill-server`, never stop a server or emulator we did not start, and an already running adb server is simply reused.

User-visible states (`AdbRoutes.States`, each with a `Hint`):

| adb state | Hint |
|---|---|
| `unauthorized` | Allow USB debugging on the phone |
| `device`, app silent | Open Webcam Link on the phone |
| `device`, app answers | Ready (route `usb-adb`) |
| `offline` or other | Unplug and replug the phone |

The user needs once: **Settings > About phone > tap Build number 7 times**, then **Developer options > USB debugging** on, then tap **Allow** on the "Allow USB debugging?" prompt (tick "Always allow from this computer").

### Redistributing platform-tools (not legal advice, check with counsel)

The `adb.exe` in Google's `platform-tools` zip comes under the **Android Software Development Kit License Agreement** (https://developer.android.com/studio/terms). Section 3.4 says that, except for components under an open-source license (section 3.5), you may not "copy ... redistribute" the SDK or any part of it, and 3.1 grants a licence only to people developing Android apps. adb's source is Apache 2.0 (AOSP), but the binaries in the zip are distributed under the SDK terms and need `AdbWinApi.dll` / `AdbWinUsbApi.dll`. Consequences for a public release:

- **Do not ship Google's platform-tools inside our installer** unless Google's licence or counsel clears it.
- Safer options, in order: (1) the installer offers an optional step that downloads `https://dl.google.com/android/repository/platform-tools-latest-windows.zip` straight from Google to `adb\` next to the tray exe, showing the licence link and requiring the user to accept it; (2) tell Android users to install platform-tools themselves (`winget install Google.PlatformTools`) and let the tray find it on PATH; (3) build adb from AOSP source and ship that under Apache 2.0 with its NOTICE (heavy).
- Wi-Fi works for Android without adb; USB is the optional extra.

### Troubleshooting (Android)

| Symptom | Fix |
|---|---|
| No Android route at all | No `adb.exe` found (see lookup order), or phone not listed in `adb devices -l` |
| State "unauthorized" | Unlock the phone and accept the USB debugging prompt; if none appears, toggle USB debugging or "Revoke USB debugging authorizations" |
| State "offline" | Replug; `adb reconnect offline` |
| "Open the Webcam Link app" | Start the Android app; it must listen on 41890 |
| Emulator shown | `emulator-5554` lists as a device and works the same way (useful for testing) |
