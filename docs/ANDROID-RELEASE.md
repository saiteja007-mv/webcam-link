# Android release (signed APK on GitHub Releases)

The Android app ships as a signed APK attached to the same GitHub release as the Windows installer. No Google Play.
Background and the reasons behind these steps: `docs/STORE-READINESS.md`, section 3.

## Version

Set in one place: `appVersion` in `android/app/build.gradle.kts`.

- `versionName` = `appVersion` (MAJOR.MINOR.PATCH), the same product version as the Windows release it ships with.
- `versionCode` is derived: `MAJOR*10000 + MINOR*100 + PATCH`. 0.2.1 -> 201, 0.3.0 -> 300, 1.0.0 -> 10000.
  It must only go up: Android refuses to install a lower `versionCode` over a higher one. Each part must stay below 100.
- The phone reports `versionName` to the PC as `appVersion` in HelloPhone and State (`docs/PROTOCOL.md`).
- Git tag for the product release: `vMAJOR.MINOR.PATCH`.

## 1. Create the release key (owner, once)

Only you run this, and you type the passwords yourself. Keep the keystore outside the repo.

```powershell
& "C:\Program Files\Android\Android Studio\jbr\bin\keytool.exe" -genkeypair -v `
  -keystore C:\keys\webcamlink-release.jks -alias webcamlink `
  -keyalg RSA -keysize 4096 -validity 10000 -dname "CN=Webcam Link, O=Saiteja Mothukuri, C=US"
```

- keytool asks for the keystore password. The keystore is PKCS12, so the key password is the same one.
- Store the password in your password manager (e.g. an entry "Webcam Link Android release key"), together with the
  alias `webcamlink` and the keystore path.
- Make two offline backups of `webcamlink-release.jks` (e.g. USB drive + encrypted cloud folder).
  **If the key is lost, no update can ever install over the published app**; every user would have to uninstall
  (and re-pair) first.
- Note the certificate fingerprint; it goes into every release note:

```powershell
& "C:\Program Files\Android\Android Studio\jbr\bin\keytool.exe" -list -v -keystore C:\keys\webcamlink-release.jks -alias webcamlink
```

`*.jks`, `*.keystore` and `keystore.properties` are in `android/.gitignore`. Never commit them.

## 2. Give the build the key

The release build reads four values, from environment variables first, else from `android/keystore.properties`:

| Name | Value |
|---|---|
| `WEBCAMLINK_KEYSTORE` | absolute path, e.g. `C:\keys\webcamlink-release.jks` |
| `WEBCAMLINK_KEYSTORE_PASSWORD` | keystore password |
| `WEBCAMLINK_KEY_ALIAS` | `webcamlink` |
| `WEBCAMLINK_KEY_PASSWORD` | key password (same as the keystore password for PKCS12) |

Preferred: set them only for the build session, so the password is never written to disk:

```powershell
$env:WEBCAMLINK_KEYSTORE = 'C:\keys\webcamlink-release.jks'
$env:WEBCAMLINK_KEY_ALIAS = 'webcamlink'
$env:WEBCAMLINK_KEYSTORE_PASSWORD = Read-Host 'Keystore password' -MaskInput   # paste from the password manager
$env:WEBCAMLINK_KEY_PASSWORD = $env:WEBCAMLINK_KEYSTORE_PASSWORD
```

Alternative: `android/keystore.properties` (gitignored, but plain text on disk) with the same four `NAME=value` lines.
Use forward slashes or doubled backslashes in the path there.

If any value is missing, `assembleRelease` stops at `validateSigningRelease` with
"Release signing is not configured. Missing: ...". It never falls back to the debug key. `test` and `lintRelease`
work without the key.

## 3. Build

```powershell
$env:JAVA_HOME = 'C:\Program Files\Android\Android Studio\jbr'
$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
cd D:\Projects\iphone-cam\android
.\gradlew.bat test lintRelease assembleRelease
Get-Item app\build\outputs\apk\release\WebcamLink-*.apk | Select-Object Name, Length, LastWriteTime   # must be from this build
```

Output: `android\app\build\outputs\apk\release\WebcamLink-<version>.apk`.

The release build runs R8 (minify + resource shrinking; rules in `android/app/proguard-rules.pro`). Keep
`app\build\outputs\mapping\release\mapping.txt` for each published version (privately, not in git): it is needed to
read stack traces from that build (`retrace` in the Android SDK command-line tools).

## 4. Verify

```powershell
$bt = "$env:LOCALAPPDATA\Android\Sdk\build-tools\36.1.0"
$apk = 'app\build\outputs\apk\release\WebcamLink-0.2.1.apk'
& "$bt\apksigner.bat" verify --verbose --print-certs $apk   # "Verifies"; certificate SHA-256 must equal the keytool one
& "$bt\zipalign.exe" -c -P 16 -v 4 $apk                       # "Verification successful" (16 KB page alignment)
& "$bt\aapt2.exe" dump badging $apk | Select-Object -First 1  # versionCode / versionName as expected
```

Then test the minified build on a real phone before publishing (R8 problems only show at runtime):

1. A phone with a debug build installed must uninstall it first: the release key differs, so `adb install -r`
   fails with `INSTALL_FAILED_UPDATE_INCOMPATIBLE`. Uninstalling clears the pairing.
2. `adb install -r WebcamLink-<version>.apk`, open it, allow camera, microphone and notifications.
3. Pair with the Windows app, stream about 10 minutes over Wi-Fi and over USB, switch lens/resolution, disconnect and
   reconnect, background the app, then Quit from the notification.

## 5. Checksum

```powershell
$apk = 'WebcamLink-0.2.1.apk'
(Get-FileHash $apk -Algorithm SHA256).Hash.ToLower() + " *$apk" | Set-Content -Encoding ascii "$apk.sha256"   # same format as the Windows .sha256
Get-Content "$apk.sha256"
```

## 6. Publish on GitHub (owner decides when)

One release per product version, holding both the Windows installer and the APK (the tray's update check compares the
release tag with the Windows version, so do not make APK-only releases).

```powershell
gh release create v0.2.1 --title "Webcam Link 0.2.1" --notes-file notes.md `
  dist\WebcamLink-Setup-0.2.1-x64.exe dist\WebcamLink-Setup-0.2.1-x64.exe.sha256 `
  android\app\build\outputs\apk\release\WebcamLink-0.2.1.apk WebcamLink-0.2.1.apk.sha256
```

(Release already exists: `gh release upload v0.2.1 <files>`.)

Release notes must contain, for the APK:

- "Android 10 or newer."
- SHA-256 of `WebcamLink-<version>.apk`.
- Signing certificate SHA-256 (from step 1), so anyone can check it with `apksigner verify --print-certs`.
- Install steps: download on the phone, open it, allow "Install unknown apps" for the browser or Files app, install,
  then turn that permission off again. Updates install over the old version and keep pairing.
- What changed.

Google's Android developer verification (registering the package name and this signing key) is a separate owner
decision: `docs/STORE-READINESS.md` section 3.6.
