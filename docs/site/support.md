---
title: Support
permalink: /support/
---

# Webcam Link support

Email: **contact@saitejamothukuri.com**. Bugs and ideas: [GitHub issues](https://github.com/saiteja007-mv/webcam-link/issues).

When you write, please include: your phone model and OS version, your Windows version, whether you use USB or Wi-Fi, the Webcam Link versions on both sides, and the Windows log file (`%LOCALAPPDATA%\WebcamLink\logs\tray-YYYYMMDD.log`). Do not send anything you do not want us to see; the log has no video or audio.

## Get started
1. Install Webcam Link on Windows 11 ([download](https://github.com/saiteja007-mv/webcam-link/releases)) and on your phone.
2. Open both apps on the same Wi-Fi, or plug the phone in. The phone appears in the Windows app.
3. Check that both screens show the same 6-digit code and press **Pair**. Once only.
4. In OBS, Zoom, Teams, Meet, Discord or your browser, choose **Webcam Link** as the camera and **CABLE Output** as the microphone.

## Install the Android app (APK)
1. Download `WebcamLink-<version>-android.apk` from the [GitHub release](https://github.com/saiteja007-mv/webcam-link/releases) on your phone.
2. Optional but recommended: compare the SHA-256 shown in the release notes with the file's (a file manager or `certutil -hashfile <file> SHA256` on a PC).
3. Open the file. Android asks to allow "Install unknown apps" for the app you opened it from (your browser or Files). Allow it, install, then switch the permission off again.
4. If Google Play Protect warns about an unknown developer, choose "Install anyway" if you trust the download.
5. Open Webcam Link and allow Camera, Microphone and Notifications.
Updating: install the newer APK over the old one; your pairing is kept. Android does not update it for you.

## Common problems
- **The phone does not show up on the PC (Wi-Fi):** both must be on the same network; guest networks and "client isolation" block it. Try USB.
- **iPhone asks for Local Network access:** allow it, otherwise the PC cannot find the phone. Settings > Privacy & Security > Local Network > Webcam Link.
- **USB, iPhone:** Windows needs Apple's "Apple Devices" app (Microsoft Store) or iTunes, and you must tap "Trust" on the phone.
- **USB, Android:** turn on USB debugging (Settings > Developer options). Wi-Fi works without it.
- **No microphone in Windows:** the PC app uses the free VB-CABLE virtual audio device; choose "CABLE Output" as the microphone.
- **The picture stops when I leave the app (iPhone):** iOS stops the camera in the background. Keep Webcam Link open.
- **The phone gets hot:** quality steps down automatically; take it out of its case, use USB cable power, or lower the resolution.
- **"Pairing no longer valid":** forget the PC in the phone app, forget the phone in the PC app, then pair again.

## Privacy
We collect nothing. See the [privacy policy]({{ '/privacy/' | relative_url }}).

## Status
Webcam Link is free and open source (GPL-3.0). It is beta software maintained by one person; replies can take a few days.
