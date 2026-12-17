# Store readiness: Webcam Link phone apps

Audit date: 2026-12-16. Read-only audit of `ios/` and `android/` at commit `958f419`; nothing was built, edited or signed.
Scope (owner decision, 2026-12-16): **iPhone app -> App Store, straight to public review** (TestFlight only as far as the upload pipeline needs it). **Android app -> signed APK on GitHub Releases, not Google Play for now** (Play is a short appendix).

Status words: **ready** = nothing to do. **missing** = work needed, no real risk. **blocker** = release cannot happen until fixed or decided. **unknown** = could not verify from here; the "fix" column says how to find out.

Sources used (all read 2026-12-16):
- Apple: [SDK minimum requirements / upcoming requirements](https://developer.apple.com/support/upcoming-requirements), [screenshot specifications](https://developer.apple.com/help/app-store-connect/reference/app-information/screenshot-specifications/), [required-reason API](https://developer.apple.com/documentation/bundleresources/describing-use-of-required-reason-api), [export compliance overview](https://developer.apple.com/help/app-store-connect/manage-app-information/overview-of-export-compliance), [App Privacy Details](https://developer.apple.com/app-store/app-privacy-details), [App Review Guidelines](https://developer.apple.com/app-store/review/guidelines), [Provide information for a complete review](https://developer.apple.com/help/app-review/before-submitting-for-review/complete-review).
- xtool: [issue #351 (LC_BUILD_VERSION SDK on Linux builds)](https://github.com/xtool-org/xtool/issues/351), [xtool App Store validation fixes commit](https://git.maproj.org/xtool.git/commit/b1dd5b2cfab298d91c5bc86b2660544561d79475), [Linux -> TestFlight experiment](https://github.com/gscalzo/linux-ios-agent-experiment).
- Google/Android: [Android developer verification](https://developer.android.com/developer-verification), [target API requirement](https://support.google.com/googleplay/android-developer/answer/11926878), [new personal account testing rules](https://support.google.com/googleplay/android-developer/answer/14151465), [foreground service declaration](https://support.google.com/googleplay/android-developer/answer/13392821), [Data safety form](https://support.google.com/googleplay/android-developer/answer/10787469), [16 KB page size](https://developer.android.com/guide/practices/page-sizes), [FGS start restrictions](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start).

---

## 1. Ranked blockers (read this first)

### iPhone (App Store)
1. **BLOCKER (unknown until proven): an xtool build has never been through App Store Connect validation.** xtool is not Xcode, so the binary and Info.plist must carry what Xcode normally stamps. Details in section 2.1. Likely-fixable, but you cannot know until one real upload validates. Plan the first upload as a throwaway validation upload (it lands in TestFlight automatically; you do not have to test it). If it cannot be made to pass, fall back to a cloud Mac build (section 2.1).
2. **BLOCKER: no privacy policy URL and no support URL exist.** Both are required to submit. They will be GitHub Pages of a repo that is still private; see section 4. Pages needs the repo public (or a paid plan), so **make the repo public (or host elsewhere) before submitting**.
3. **BLOCKER: App Review cannot test the app without a Windows PC.** Guideline 2.1 expects a working path or hardware and a demo video; you must attach a real video (not a screen recording) of pairing and streaming, plus review notes. The built-in Test pattern (`ios/Sources/IPhoneCam/SettingsView.swift:44`) lets a reviewer see something without a PC; mention it in the notes.
4. **BLOCKER (small): bundle is missing `PrivacyInfo.xcprivacy`** (the app reads `UserDefaults`, a required-reason API; uploads without it are rejected since 2024-05-01). Also missing: `ITSAppUsesNonExemptEncryption`, the `DT*` SDK keys, and a real asset-catalog app icon. All fixable in the build/packaging step.
5. **HUMAN DECISION before the first outside contribution: add an App Store additional permission to the GPL.** You own all code now, so you can; `CONTRIBUTING.md:63-65` says contributions are GPL-3.0-or-later with no CLA, so after the first merged outside PR you could no longer add it alone. Section 2.4.
6. **Needs a human (account side):** app name "Webcam Link" availability (unknown, can only be reserved in App Store Connect), age-rating questionnaire (new system), EU DSA trader status, export-compliance answer, seller identity (personal name vs organization).

### Android (signed APK on GitHub Releases)
1. **MISSING (not a blocker for the code): no release signing and R8 is off.** `android/app/build.gradle.kts:22-26` has a `release` build type with `isMinifyEnabled = false` and no `signingConfig`, so `assembleRelease` produces an unsigned APK that will not install. Steps in section 3.
2. **HUMAN DECISION: Google's developer verification** applies to apps on certified Android devices regardless of where they are downloaded; it starts 2026-09-30 in Brazil, Indonesia, Singapore and Thailand and goes global in 2027 (see section 3.6). Decide whether to register `com.saiteja.webcamlink` + the release signing key (there is an open-source registry path and a "limited distribution" account for up to 50 devices). Fees: unknown, check the FAQ before the first public release.
3. **RISK (code): the camera foreground service is `START_STICKY`** (`android/app/src/main/java/com/saiteja/webcamlink/CamService.kt:52`). On Android 12+ the system may restart a killed sticky service in the background, and a `camera` service cannot be created from the background, so that restart throws. Not a store issue for an APK, but a real crash path. Suggested: catch the exception and `stopSelf()`, or return `START_NOT_STICKY`.
4. **MISSING: the phone has no update path.** Details and a cheap fix in section 3.5.

---

## 2. iPhone / App Store checklist

| Item | Status | Evidence | Fix |
|---|---|---|---|
| Build SDK: uploads must use Xcode 26+ / iOS 26 SDK (since 2026-04-28) | unknown | Apple upcoming-requirements page. xtool uses an SDK extracted from an Xcode .xip; version not recorded in repo | Use an SDK extracted from Xcode 26 or newer. `xtool sdk status` shows which one |
| Mach-O `LC_BUILD_VERSION` records the real SDK, not the deployment target | **blocker (unknown)** | xtool issue #351: on Linux the `sdk` field repeats the deployment target; reproduced on xtool 2.0.0-beta.1 as of 2026-11-16; a fix was being written. App is `platforms: [.iOS(.v26)]` (`ios/Package.swift:73`) so the Mach-O will claim SDK 26.0 at minimum | Check with `llvm-objdump --macho --private-headers <app>/IPhoneCam \| grep -A4 LC_BUILD_VERSION`. If `sdk` is wrong use an xtool build with the #351 fix, or relink with `-platform_version ios 26.0 <real SDK>` (the maproj commit does exactly this) |
| Info.plist `DTPlatformName/DTPlatformVersion/DTSDKName/DTSDKBuild/DTPlatformBuild/DTXcode/DTXcodeBuild` | **blocker** | `ios/Info.plist` has none. Upload validation errors without them (missing `DTPlatformName` = 90507; unknown `DTSDKBuild` = rejected as SDK not allowed, per the xtool App Store fixes commit) | Stamp the **real** values from the Xcode archive the SDK came from (`ProductBuildVersion` of the SDK, Xcode `DTXcode`/`DTXcodeBuild`). Do not fake an SDK to dodge the rule; the Linux experiment repo says the same. Check whether your xtool already stamps them (the maproj commit adds it) |
| Distribution signing (Apple Distribution cert + App Store provisioning profile for the **clean** bundle id) | missing | `ios/xtool.yml:58` already has the clean id `com.saiteja.webcamlink`; the `XTL-KN2P7U6DT4.` prefix is only added by xtool for dev/Ad Hoc signing | Register `com.saiteja.webcamlink` in the portal (no prefix), create an `IOS_APP_STORE` profile, sign with the Distribution cert. Never reuse the Ad Hoc id for the store |
| App icon: 1024x1024, no alpha, in an asset catalog | missing | `ios/Resources/AppIcon.png` is 1024x1024 RGB (no alpha, ok). But it ships as loose PNGs + `CFBundleIcons` (`ios/Info.plist:17-26`, `ios/xtool.yml:61-66`), no `Assets.car` | Compile an asset catalog with a single 1024 universal AppIcon (the Linux experiment repo uses a single-size icon catalog; errors 90562 / processing hangs happen with other forms) |
| `PrivacyInfo.xcprivacy` | **blocker** | No file in `ios/`. `UserDefaults` used at `ios/Sources/IPhoneCam/AppModel.swift:22` and `:68` -> category `NSPrivacyAccessedAPICategoryUserDefaults`, reason `CA92.1` (app's own data). Rule: apps without it are rejected since 2024-05-01 | Add manifest: `NSPrivacyTracking=false`, `NSPrivacyTrackingDomains=[]`, `NSPrivacyCollectedDataTypes=[]`, `NSPrivacyAccessedAPITypes=[UserDefaults/CA92.1]`. Put it in the app root via `xtool.yml` `resources`. I found no other required-reason API in the sources (no file timestamps, disk space, system uptime; thermal state and battery level are not on the list). Re-scan after any change |
| Camera purpose string | ready | `ios/Info.plist:28-29` states what and why | none |
| Microphone purpose string | ready | `ios/Info.plist:30-31` | none |
| Local Network purpose string + Bonjour service | ready | `ios/Info.plist:32-37` (`_iphonecam._tcp`), matches `ios/Sources/IPhoneCam/PeerServer.swift:27` | none |
| Photos (add only) purpose string | ready | `ios/Info.plist:38-39`; code uses `.addOnly` at `ios/Sources/IPhoneCam/Recorder.swift:93` | none |
| Background modes | ready | No `UIBackgroundModes` in the plist, and none needed: the app pauses on background and tells the PC (`AppModel.swift:228-237`, 2 s `beginBackgroundTask` only to send that message) | State "keep the app open while streaming" in the listing (no hidden background camera) |
| Permission flow does not gate the app on a system permission (5.1.1) | unknown | Not exercised in this audit | Deny each permission once on a device and confirm the app explains and stays usable |
| Third-party code / SDKs | ready | `ios/Package.swift:78-80`; `swift-crypto` is Linux-test-only (`ios/Packages/IPhoneCamCore/Package.swift:13`); the app links only Apple frameworks | App Privacy: "no data collected" holds |
| Export compliance (`ITSAppUsesNonExemptEncryption`) | **unknown / human decision** | Key absent from `ios/Info.plist`. App does its own ECDH P-256 + HKDF + AES-256-GCM (`ios/Packages/IPhoneCamCore/Sources/IPhoneCamCore/Identity.swift:16-36`, `SessionCrypto.swift:8,40`) for the phone-to-PC link, via CryptoKit | It is **not** "no encryption", so do not blindly set `NO`. The algorithms are standard (nothing proprietary), but Apple's flow asks whether you use standard encryption in addition to the OS's, and some answers need an annual self-classification report to the US BIS and, for France, extra documents. Also the source is public, which has its own US rule; **I did not verify the EAR text**. Decide with the questionnaire in App Store Connect open (`Overview of export compliance` page) and keep a copy of the answers. Once decided, set the plist key so the prompt never appears again |
| App Privacy "nutrition label" | missing | n/a | Answer "No, we do not collect data from this app". Reasoning: camera/mic/video go only to the user's own paired PC, end-to-end encrypted, never to the developer or a third party. Draft in `docs/store/app-store-listing.md` |
| Privacy Policy URL (required) | **blocker** | no page exists | Section 4. Draft: `docs/site/privacy.md` |
| Support URL (required) | **blocker** | no page exists | Section 4. Draft: `docs/site/support.md` |
| Review demo: app needs a Windows PC (2.1) | **blocker** | `docs/PROTOCOL.md` transport is phone <-> Windows app | Record a real-device video of pair + stream; add review notes; point at Test pattern. Provide contact email `contact@saitejamothukuri.com` |
| Screenshots: at least one for iPhone "Dynamic Island (medium display)" (1179x2556) or scaled from the 6.9" size | missing | Only Android/Windows screenshots exist (`docs/images/screens/`); no iPhone ones | Capture real iPhone portrait/landscape shots. Accepted sizes include 1320x2868 and 1290x2796 (Apple screenshot spec). No alpha. Up to 10 per size. App is landscape-first, so landscape shots (2868x1320) are fine |
| iPad | unknown | `ios/Info.plist` has no `UIDeviceFamily`; xtool decides it | Inspect the built plist. If iPad is included you need 13" iPad screenshots and iPad orientations. Prefer iPhone-only |
| Minimum OS | **human decision** | `ios/Package.swift:73` = iOS 26 only | Fine for a store submission (Apple requires deployment target >= 13), but excludes everyone on iOS 25 and older. Lower it only if the code truly supports it (not checked) |
| Orientation / full screen | ready | `UIRequiresFullScreen`, portrait + both landscapes (`ios/Info.plist:41,47-52`) | none |
| Age rating (new system, answered per app) | missing | Apple: all ratings were migrated 2026-01-31; new questions are mandatory | Answer in App Information. Expect 4+ (no objectionable content, no user-generated content, no web access) |
| EU DSA trader status | missing | Apple upcoming requirements: required to submit updates and to stay available in the EU | Declare trader / non-trader in App Store Connect. If trader, the postal address and phone are shown publicly |
| App name "Webcam Link" | unknown | cannot be checked without App Store Connect | Reserve it when creating the app record. Fallbacks: "Webcam Link for Windows", "Webcam Link Camera" |
| Version / build numbers | missing | `ios/Info.plist:10-13` = 0.2.1 build 5 | Decide the public version (1.0.0?). Build numbers must increase on every upload |
| Seller name | **human decision** | personal vs organization | Individual accounts show your legal name publicly |
| GPL vs App Store terms | **human decision** | `LICENSE`, `CONTRIBUTING.md:63-65` | Section 2.4 |
| Content rights / advertising identifier / encryption questions in the submit form | missing | none used | No IDFA, no ads, no third-party content |

### 2.1 Can an xtool (non-Xcode) build pass upload validation?
Probably yes, and other people have done it (a Linux -> xtool -> TestFlight walkthrough exists, linked above), but only with care, and it is the largest single risk:
- App Store Connect checks the Info.plist `DT*` keys and the Mach-O SDK version. xtool for plain development builds does neither correctly on Linux. Open xtool issue #351 (opened 2026-10-15; maintainer confirmed on 2026-11-16 and was implementing a fix) says the linked SDK is recorded wrongly. A separate commit in a fork shows the needed stamping.
- You need the genuine SDK from an Xcode 26+ `.xip` (an Apple Developer download) and its real build strings.
- Check the build on a real validation upload before spending time on metadata. Order of work: (1) get a validated build, (2) everything else.
- **Options if it will not validate:** (a) a cloud Mac: GitHub Actions `macos` runner with Xcode 26 (availability of the image: unknown, check) or a rented Mac, building the same sources with an Xcode project that wraps `ios/Package.swift`; (b) Xcode Cloud (needs an Xcode project and a repo it can read); (c) borrow a Mac for one release. All of them need an Xcode project (`xcodebuild archive`) because the repo is SwiftPM + xtool only. A cloud Mac is the safe fallback, not the plan.
- Build number and API: App Store Connect API key exists (owner said). Upload path: `xtool` ASC upload (maproj fork) or `asc builds upload` (used by the Linux experiment) or Transporter on a Mac. Treat the exact tool as unknown.

### 2.2 First upload, then straight to review (exact steps)
Do these in order. **Human-only steps are marked (you).**
1. (you) Make the repo public and publish the GitHub Pages site so the Privacy Policy and Support URLs resolve (section 4).
2. (you) Apple Developer portal: register App ID `com.saiteja.webcamlink` (clean, no `XTL-` prefix). Create an App Store provisioning profile and an Apple Distribution certificate (private key stays on your machine, never in git).
3. (you) App Store Connect: New App -> iOS, name **Webcam Link** (or a fallback), primary language English (US), bundle id above, SKU e.g. `webcamlink-ios`.
4. Packaging (code work, not done in this audit): add `PrivacyInfo.xcprivacy`, `ITSAppUsesNonExemptEncryption` (after your decision), `DT*` keys, a compiled icon catalog; set the public version/build; build with xtool using the real Xcode 26+ SDK; sign with the Distribution profile.
5. Verify before uploading: `LC_BUILD_VERSION` sdk field is real; plist has the `DT*` keys; `codesign`/`zsign` verify passes; the .ipa installs on your iPhone only if re-signed for dev (distribution builds do not install directly).
6. Upload the .ipa (ASC API key). Wait for processing to turn **Valid**. The build also shows in TestFlight automatically; you do not need to run a TestFlight test. If it fails, the error code decides: 90507 missing DT keys, 90725/SDK-not-allowed wrong SDK recorded, 90562 bad Assets.car, ITMS-91053 missing privacy manifest declaration.
7. (you) Fill the version page: description, keywords, promo text, what's new, screenshots, support URL, marketing URL (optional), privacy URL, copyright, categories (Photo & Video; secondary Utilities), age rating answers, content rights, price Free, availability, App Privacy answers, export compliance, DSA trader status. Text is drafted in `docs/store/app-store-listing.md`.
8. (you) App Review Information: contact name/phone/email, review notes + the demo video link. Notes must say: needs a free Windows companion app, nothing connects to the internet, how Test pattern works, and which screens appear on first launch.
9. Select the uploaded build, **Add for Review**, submit. Release: manual or automatic as you prefer.
Expect rejection reasons to check first: 2.1 (could not test), 5.1.1 (purpose strings, privacy policy), 4.2 (minimum functionality, "it is only a remote for another app"; the camera/mic function runs on the phone, so it is on solid ground, but say so in the notes).

### 2.3 TestFlight
Not needed for submission. Uploads show up there anyway. Only use external TestFlight if you want outside testers; that has its own Beta App Review.

### 2.4 GPL-3.0 vs App Store
- Apple's terms add restrictions the GPL forbids further restricting (the well-known VLC dispute, FSF, 2010-2011). Other open-source iOS projects solve it with an extra permission under GPLv3 section 7 ("App Store distribution exception"); examples found: `AetherKiri/Aether COPYING.iOS`, `Stuey3D/VibeSDR APPSTORE-EXCEPTION.md`.
- Because the repo owner owns all code, you may add that permission yourself (license text is your call). **Do it before merging any outside PR**, or collect each contributor's consent. Suggested actions (not done here): add `COPYING.iOS`/`APPSTORE-EXCEPTION.md`, add the sentence to `LICENSE`'s preamble or README, and add a short CLA line or "inbound = outbound + App Store exception" to `CONTRIBUTING.md`. Ask a lawyer if you want certainty; I am not one.
- Third-party code in the iOS app: none besides Apple frameworks, so no other copyright holder is blocking.

---

## 3. Android: signed APK on GitHub Releases

> **Update 2026-12-16 (implemented in `android/`):** release signing from `WEBCAMLINK_*` environment variables or a
> gitignored `android/keystore.properties` (fails without it, never debug-signed), R8 minify + resource shrinking,
> `CamService` now `START_NOT_STICKY` with a null-intent guard (blocker 3), version 0.2.1 / versionCode 201 (3.3 scheme),
> APK named `WebcamLink-<version>.apk`. A throwaway-key release build passed tests, lint, `apksigner verify` and
> `zipalign -c -P 16`. The exact owner steps are now in `docs/ANDROID-RELEASE.md`; where 3.1-3.4 below differ (property
> names, APK name), that file wins. Still open: runtime test of the minified build on a phone, the real key (3.1), 3.6.

Current state (evidence):

| Item | Status | Evidence | Fix |
|---|---|---|---|
| `applicationId` / namespace | ready | `android/app/build.gradle.kts:8,11` = `com.saiteja.webcamlink` | Never change once released: updates match on it |
| `compileSdk` / `targetSdk` | ready | `build.gradle.kts:12,17` = 36 | Meets Google's Play rule too (new apps and updates must target API 36+ from 2026-08-31, Play help page) |
| `minSdk` | ready | `build.gradle.kts:16` = 29 (Android 10) | none |
| `versionCode` / `versionName` | missing | `build.gradle.kts:18-19` = 1 / "0.1.0" | Adopt the policy in 3.3 |
| Release build type | **missing** | `build.gradle.kts:22-26`: `isMinifyEnabled = false`, no `signingConfig` | 3.1 and 3.2 |
| Native libraries / 16 KB alignment | unknown | No app `.so` of its own, but the debug APK has `lib/*/libandroidx.graphics.path.so` (from Compose). `app/build/outputs/apk/debug/app-debug.apk` inspected | Only Play enforces 16 KB, but modern phones use it. After building release, run `zipalign -c -P 16 -v 4 app-release.apk` (or APK Analyzer). Current Compose BOM (`2026.06.01`, `build.gradle.kts:47`) should ship aligned libs; confirm |
| Permissions | ready | `AndroidManifest.xml:7-17`: CAMERA, RECORD_AUDIO, INTERNET (local sockets), network/Wi-Fi state, multicast, POST_NOTIFICATIONS, FGS camera + microphone, WAKE_LOCK | All are used. No location, contacts, storage |
| Foreground service types | ready | `AndroidManifest.xml:37-40` `camera|microphone`; code adds the mic type only if RECORD_AUDIO granted (`CamService.kt:40-44`) | none for APK |
| Camera FGS restart | **risk** | `CamService.kt:52` `START_STICKY` | See blocker 3 |
| Backups | ready | `AndroidManifest.xml:21` `allowBackup=false` (identity keys must not be restored on another phone) | none |
| Cleartext / network security config | ready | no HTTP; raw TCP on port 41890 (`net/PeerServer.kt:98`) | no config needed |
| Key storage | ready | AES-GCM wrap key in Android Keystore (`Stores.kt:38-42,79-85`) | none |
| Launcher icon | missing (cosmetic) | `res/mipmap-anydpi/ic_launcher.xml:2-6` uses the opaque RGB 432x432 `ic_launcher_fg.png` as foreground **and monochrome**; a monochrome layer needs a transparent silhouette, so "themed icons" show a solid blob | Provide a real alpha monochrome drawable |
| USB instructions in the UI | ready | `ui/MainActivity.kt:310` mentions `adb forward` | Fine for an APK; the Windows app does the forwarding |
| Own update check | **missing** | grep for update/GitHub in `android/app/src/main/java`: nothing. Windows `UpdateCheck.cs` reads `releases/latest` for the Windows version only | 3.5 |

### 3.1 Create the release keystore (you; the keystore never goes in git)
Keep it outside the repo, e.g. `C:\keys\webcamlink-release.jks`, with two offline backups. **If you lose it, you can never ship an update that installs over the old app** (users must uninstall first).
```powershell
keytool -genkeypair -v -keystore C:\keys\webcamlink-release.jks -alias webcamlink `
  -keyalg RSA -keysize 4096 -validity 10000 -dname "CN=Webcam Link, O=Saiteja Mothukuri, C=US"
keytool -list -v -keystore C:\keys\webcamlink-release.jks -alias webcamlink   # note the SHA-256 fingerprint
```
Put passwords in `%USERPROFILE%\.gradle\gradle.properties` (not the repo):
```
WEBCAMLINK_STORE_FILE=C:/keys/webcamlink-release.jks
WEBCAMLINK_STORE_PASSWORD=...
WEBCAMLINK_KEY_ALIAS=webcamlink
WEBCAMLINK_KEY_PASSWORD=...
```
Add `*.jks` and `*.keystore` to `.gitignore` if not already covered (I did not check the root list beyond its first lines).

### 3.2 Gradle changes (proposal only; I did not edit the file)
In `android/app/build.gradle.kts`:
```kotlin
signingConfigs {
    create("release") {
        val f = providers.gradleProperty("WEBCAMLINK_STORE_FILE").orNull
        if (f != null) {
            storeFile = file(f)
            storePassword = providers.gradleProperty("WEBCAMLINK_STORE_PASSWORD").get()
            keyAlias = providers.gradleProperty("WEBCAMLINK_KEY_ALIAS").get()
            keyPassword = providers.gradleProperty("WEBCAMLINK_KEY_PASSWORD").get()
        }
    }
}
buildTypes {
    release {
        isMinifyEnabled = true
        isShrinkResources = true
        proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        signingConfig = signingConfigs.getByName("release")
    }
}
```
Add `android/app/proguard-rules.pro` (can start empty; kotlinx.serialization ships its own consumer rules). **Test the minified build on a real phone**: pair, stream, Camera2 + MediaCodec, reconnect. R8 can break JSON classes or reflection (not checked). AGP signs with v2/v3 and zip-aligns automatically.

Build and verify:
```powershell
cd android; .\gradlew assembleRelease
apksigner verify --print-certs app\build\outputs\apk\release\app-release.apk   # fingerprint must equal the keytool one
```

### 3.3 Version policy
- `versionName` = the product version, same MAJOR.MINOR.PATCH as the Windows release it ships with (the tray's update check compares `tag_name`, see 3.5).
- `versionCode` = `MAJOR*10000 + MINOR*100 + PATCH` (0.1.0 -> 100, 0.2.3 -> 203, 1.0.0 -> 10000). Strictly increasing; never reuse. (Current `1` is fine only for the first test build.)
- Git tag `vMAJOR.MINOR.PATCH` for the whole product release.

### 3.4 Release assets
- Name: `WebcamLink-<versionName>-android.apk` (e.g. `WebcamLink-0.2.0-android.apk`).
- In the same GitHub release as the Windows installer (`WebcamLink-Setup-<version>-x64.exe`).
- Release notes must contain:
  - SHA-256 of the APK: `certutil -hashfile WebcamLink-0.2.0-android.apk SHA256`
  - Signing certificate SHA-256 (from `keytool -list`), so people can check `apksigner verify --print-certs`
  - "Android 10 or newer" and what changed.
- Optionally attach a `.sha256` file like the Windows installer already has (`dist/WebcamLink-Setup-0.1.0-x64.exe.sha256`).

### 3.5 Install and update
Sideload instructions for the release page / support page (drafted in `docs/site/support.md`):
1. Download the APK on the phone (or copy it over USB).
2. Open it; Android asks to allow "Install unknown apps" for the app you used (browser or Files). Allow, install, then turn the permission off again.
3. Play Protect may show a prompt for an app from an unknown developer. Choose "Install anyway" or "Scan app" if you trust the source.
4. Open Webcam Link, allow Camera and Microphone (and Notifications), pair.
Updates: an APK signed with the same key and a higher `versionCode` installs over the old one and keeps pairing. **The phone app has no update check, and sideloaded apps do not update themselves.** Findings:
- Windows tray: `windows/src/IPhoneCam.Tray/Core/UpdateCheck.cs:24` reads `https://api.github.com/repos/saiteja007-mv/webcam-link/releases/latest` and compares `tag_name` with the Windows version. Because APK and installer share one release, a new APK-only release would make the tray say "update available" with nothing new for Windows. **Keep one product version per release** (bump both), or ship APK-only fixes as the same tag's re-upload.
- The phone already reports its version to the PC (`appVersion` in HelloPhone, `docs/PROTOCOL.md`, and the Android code at `Core.kt:88,95,104`). **Cheapest fix: let the tray compare the phone's `appVersion` with the latest release and show "Update the phone app" with a link.** The phone needs no network code. Alternative: an in-app "Check for updates" link opening the release page (needs no permission; `INTERNET` is already declared). I did not implement either (windows/ is being edited by another agent).

### 3.6 Developer verification (watch item)
Android developer verification is a Google program: apps must be registered by a verified developer to install on certified devices. Dates (Android Developers, 2026-12-16): protections began 2026-09-30 for users in Brazil, Indonesia, Singapore and Thailand and "will expand globally in 2027"; power users can still sideload an unregistered app through an "Advanced flow" (reboot plus a 24-hour wait). Paths: register on the Android Developer Console (for apps distributed only outside Play), a free "limited distribution" account (up to 50 devices, no government ID or fee), or the open-source registry. Registration binds the package name to your signing key, so **create the release keystore first**, then register. Fees and exact install behaviour for APKs from GitHub: unknown, read the FAQ and decide.

### 3.7 First APK release (exact steps)
1. (you) Create the keystore and gradle properties (3.1).
2. Apply the gradle change (3.2); bump `versionCode`/`versionName`; add R8 rules if the minified build misbehaves.
3. `.\gradlew assembleRelease`; `apksigner verify --print-certs`; `zipalign -c -P 16 -v 4`.
4. Install on a real phone with `adb install -r`; pair with the Windows build; stream 10 minutes over Wi-Fi and USB; deny/allow permissions once.
5. Rename to `WebcamLink-<ver>-android.apk`; compute SHA-256; publish with the Windows installer in one GitHub release with the checksums and cert fingerprint.
6. (you) Register package + key with Android developer verification if you choose to (3.6).

### Appendix: what a future Google Play release would still need
- Release as an **AAB** (`bundleRelease`) with **Play App Signing**; the keystore above becomes the upload key.
- New personal developer account (created after 2023-11-13): a closed test with at least 12 testers opted in for 14 continuous days before production access (Play help page). Accounts older than that date are exempt (age of your account: unknown).
- Play Console declarations: **foreground service types** `camera` and `microphone` with description, impact if interrupted, and a **demo video** of a user starting a stream; Data safety (answer: no data collected or shared, the stream is end-to-end encrypted between the phone and the user's own PC, which Google lets you omit; a privacy URL is still required); content rating (IARC; all "No"); target audience adults/teens (not children); App access notes (needs a Windows companion).
- Listing assets: 512x512 icon (exists: `docs/branding/final/play-store-512.png`), **1024x500 feature graphic (missing)**, phone screenshots (2+; current ones in `docs/images/screens` are low-res, recapture), short description <= 80, full <= 4000. Draft: `docs/store/google-play-listing.md`.
- Target API 36 and `compileSdk` 36 already satisfy the 2026-08-31 rule; 16 KB alignment must pass; the `START_STICKY` camera service issue should be fixed first.

---

## 4. Privacy policy and support pages (GitHub Pages)
- **Recommendation: put the site in `docs/site/` and publish with a GitHub Actions Pages workflow** (upload-pages-artifact with `path: docs/site`). Reason: branch-based Pages can only serve `/` or `/docs`; `/docs` would publish internal files (`docs/superpowers`, `docs/MORNING.md`, branding research, etc.).
- Drafts are in `docs/site/` ready to be moved to `docs/site/` (front matter sets the permalinks). URLs they will get:
  - `https://saiteja007-mv.github.io/webcam-link/` (landing)
  - `https://saiteja007-mv.github.io/webcam-link/privacy/` (Privacy Policy URL)
  - `https://saiteja007-mv.github.io/webcam-link/support/` (Support URL)
- GitHub Pages for a **private** repo needs a paid plan; the repo is going public later, so submit after that. Do not enter the URLs in the store forms until they return 200.
- Contact for everything: `contact@saitejamothukuri.com`.
- If the repo is renamed, all three URLs change; keep the name `webcam-link`.

## 5. What I could not verify
- App name availability; Apple Developer account type and seller name; age of any Play account.
- Whether the current xtool build already stamps `DT*` keys / the correct SDK (no built `.app` was inspected; I did not build).
- Final plist after xtool (e.g. `UIDeviceFamily`).
- The export-compliance answer (needs your decision in App Store Connect and possibly legal advice).
- R8 behaviour of the minified release build; 16 KB alignment of the release APK.
- Developer verification fees and how APKs from GitHub are treated outside the four launch countries.
- GitHub Actions macOS runner availability of Xcode 26+ (only matters for the fallback).
