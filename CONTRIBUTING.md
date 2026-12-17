# Contributing to Webcam Link

Thanks for helping. Bug reports, fixes, translations and new phone support are all welcome.

## Before you start

- **Bugs and ideas:** open an issue first (there are templates). For a bug, attach the Windows log
  (`%LOCALAPPDATA%\WebcamLink\logs\tray-YYYYMMDD.log`) and say which phone, OS version and route (USB or Wi-Fi).
- **Bigger changes:** describe the plan in an issue so nobody builds the same thing twice.
- **Security problems:** don't open a public issue. Use GitHub's private vulnerability reporting on this repo.

## Repository layout

| Path | What it is |
|---|---|
| `windows/` | The Windows app (.NET 10): tray app, virtual camera source (NativeAOT COM), transport, media, frame channel |
| `ios/` | The iPhone app (SwiftUI), plus the `IPhoneCamCore` package shared logic |
| `android/` | The Android app (Kotlin, Jetpack Compose, Camera2, MediaCodec) |
| `installer/` | Inno Setup script for the Windows installer |
| `docs/PROTOCOL.md` | The wire protocol. Phone and PC must both follow it; change it only with matching changes on all sides |
| `protocol/test-vectors.json` | Shared crypto and framing vectors. All three implementations test against them |

Internal identifiers (C# namespaces, the `_iphonecam._tcp` service type, HKDF labels) keep their original names on
purpose: they are part of the protocol, not the brand.

## Building and testing

### Windows (Windows 11, .NET 10 SDK, Visual Studio Build Tools for NativeAOT)

```powershell
# vswhere must be on PATH for the NativeAOT publish
$env:Path = "C:\Program Files (x86)\Microsoft Visual Studio\Installer;$env:Path"
pwsh -File scripts\build-windows.ps1      # all test suites + publish
pwsh -File scripts\build-installer.ps1    # dist\WebcamLink-Setup-<version>-x64.exe (needs Inno Setup 6)
```

`windows\publish\PhoneSim\PhoneSim.exe --lan --auto-pair` simulates a phone, so most Windows work needs no phone.

### iPhone (no Mac needed)

Built with [xtool](https://github.com/xtool-org/xtool) on Linux or WSL:

```bash
scripts/build-ios.sh          # core package tests + app build
```

### Android (Android Studio or the SDK command-line tools, JDK 17+)

```bash
cd android
./gradlew test assembleDebug
```

## Pull requests

- One topic per pull request. Keep unrelated formatting changes out.
- New behaviour comes with a test; a bug fix comes with a test that failed before the fix.
- All test suites for the parts you touched must pass.
- Protocol changes update `docs/PROTOCOL.md`, the test vectors, and all three implementations in the same PR.
- User-facing text: short, plain sentences.

## License of contributions

Webcam Link is licensed under GPL-3.0-or-later. By sending a pull request you agree that your contribution is
licensed under the same terms.
