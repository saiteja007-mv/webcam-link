# App Store listing draft: Webcam Link (iPhone)

Draft, 2026-12-16. Every claim below is in the code or README; check each against the build you submit. Limits are Apple's current field limits (name 30, subtitle 30, promo 170, description 4000, keywords 100, what's new 4000).

## Fields

| Field | Text | Chars |
|---|---|---|
| Name | Webcam Link | 11 |
| Subtitle | Your phone as a PC webcam | 25 |
| Promo text (editable without review) | Free, no ads, no account. Use your iPhone camera and mic in every Windows app over USB or Wi-Fi. Needs the free Webcam Link app on Windows 11. | ~145 |
| Keywords | webcam,camera,microphone,mic,usb,wifi,streaming,virtual camera,pc,windows,video call,live,record,4k | 99 |
| Primary category | Photo & Video | |
| Secondary category | Utilities | |
| Support URL | https://saiteja007-mv.github.io/webcam-link/support/ | |
| Marketing URL (optional) | https://saiteja007-mv.github.io/webcam-link/ | |
| Privacy Policy URL | https://saiteja007-mv.github.io/webcam-link/privacy/ | |
| Copyright | 2026 Saiteja Mothukuri | |
| Price | Free | |
| Contact (public support email) | contact@saitejamothukuri.com | |

Keyword note: third-party names (Zoom, Teams, OBS, Discord) are left out of the keywords and subtitle on purpose; Apple rejects other companies' trademarks there. The description names them only as apps the webcam works in.

## Description (<= 4000)

Webcam Link turns your iPhone into a sharp, low-latency webcam and microphone for your Windows PC.

IMPORTANT: Webcam Link needs the free Webcam Link app on a Windows 11 PC. Install that first (link on our website), then pair your phone once.

HOW IT WORKS
1. Open Webcam Link on your iPhone and on your PC.
2. Connect with a USB cable or the same Wi-Fi.
3. Check that both screens show the same 6-digit code and tap Pair. You only do this once.
4. In OBS, Zoom, Microsoft Teams, Google Meet, Discord or your browser, choose "Webcam Link" as the camera.

WHAT YOU GET
- Up to 4K video from your iPhone camera
- Switch between ultra-wide, wide, telephoto and front camera
- Manual focus, exposure, ISO, shutter speed and white balance, from the phone or from the PC
- Torch
- Background blur on the phone, so every app gets it
- Record a clean copy on the phone and save it to Photos (optional)
- Your iPhone microphone as a Windows microphone
- Works over USB (lowest delay, phone keeps charging) or Wi-Fi, and switches automatically
- Pair up to four phones; each shows up as its own camera
- Quality steps down by itself when the phone gets hot
- Screen dims while streaming to save battery

PRIVATE BY DESIGN
- No account, no ads, no analytics, no servers
- Video and audio go only to your own PC, on your own network or cable, and are end-to-end encrypted after pairing
- Free and open source

GOOD TO KNOW
- Keep the app open while streaming. iOS stops the camera when an app goes to the background.
- For the microphone on Windows, the PC app uses the free VB-CABLE virtual audio device (the installer helps you set it up).
- For USB, Windows needs Apple's "Apple Devices" app (Microsoft Store) or iTunes.

Needs iOS 26 or later.

## What's new (first release)
First release. Pair your iPhone with Webcam Link for Windows and use it as a webcam and microphone over USB or Wi-Fi.

## App Privacy ("nutrition label") answers
- "Do you or your third-party partners collect data from this app?": **No.**
- Reasoning to keep ready for review: camera, microphone and the device name go only to the user's own paired PC, end-to-end encrypted, and never to the developer or any third party. The app has no analytics, no ads, no accounts and links no third-party code.
- Tracking: **No.** Tracking domains: none.
- Privacy manifest (`PrivacyInfo.xcprivacy`): no collected data types; accessed API: UserDefaults, reason CA92.1.
- Recorded clips: saved to the user's Photos only when the user taps record (add-only permission); not uploaded.

## Age rating questionnaire (answers)
All content descriptors: None / No (no violence, sexual content, profanity, gambling, horror, medical info, weapons). Unrestricted web access: No. User-generated content: No. Messaging or chat: No. Expected rating: 4+ (confirm in App Store Connect; the questionnaire changed in 2026).

## Export compliance
The app uses ECDH P-256, HKDF-SHA256 and AES-256-GCM through CryptoKit for the phone-to-PC link. **Human decision, not answered here.** Open the questionnaire in App Store Connect with the "Overview of export compliance" page, record the answers, then set `ITSAppUsesNonExemptEncryption` accordingly.

## Review notes (paste into App Review Information)
Webcam Link is the phone side of a camera/microphone system: it sends the iPhone camera and microphone to the user's own Windows PC, where the free Webcam Link for Windows app presents it as a webcam. You will not have a paired PC, so please see the demo video (link: ...), which shows pairing and streaming on a real iPhone and PC.
To explore without a PC: open the app, allow Camera, Microphone and Local Network, then open Settings and turn on "Test pattern" (an animated test picture replaces the camera). Local Network is used only to let the user's own PC find the phone on their Wi-Fi (Bonjour `_iphonecam._tcp`, TCP port 41890). Photos (add only) is used only if the user records a clip on the phone. No account, no sign-in, no purchases, no ads, no data leaves the phone except the encrypted stream to the paired PC.
Contact: contact@saitejamothukuri.com

## Screenshots to capture (real iPhone, no alpha)
Landscape (2868x1320 or 2796x1290) and/or portrait (1320x2868 or 1290x2796), 3 to 6 images:
1. Live camera screen with controls (the main view).
2. Pairing sheet with the 6-digit code.
3. Settings screen.
4. "Waiting for PC / connected" status screen.
5. Optional: split image showing the Windows app preview beside the phone.
Do not show real names, contacts or the Windows desktop with private windows.
