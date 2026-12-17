# Google Play listing draft: Webcam Link (Android), for later

Not used now (Android ships as a signed APK on GitHub Releases, see `docs/STORE-READINESS.md`). Kept so a future Play release has its text ready. Limits: title 30, short description 80, full description 4000.

| Field | Text |
|---|---|
| App name | Webcam Link |
| Short description (<= 80) | Use your phone as a free webcam and microphone for your Windows PC. (69) |
| Category | Tools (alternative: Photography) |
| Contact email | contact@saitejamothukuri.com |
| Website | https://saiteja007-mv.github.io/webcam-link/ |
| Privacy policy URL | https://saiteja007-mv.github.io/webcam-link/privacy/ |
| Tags | webcam, camera, microphone, streaming |

## Full description
Webcam Link turns your Android phone into a sharp, low-latency webcam and microphone for your Windows PC.

IMPORTANT: it needs the free Webcam Link app on a Windows 11 PC. Install that first, then pair your phone once.

How it works
1. Open Webcam Link on your phone and on your PC.
2. Connect over the same Wi-Fi or with a USB cable (USB needs USB debugging turned on; the Windows app guides you).
3. Check that both screens show the same 6-digit code and tap Pair. You only do this once.
4. Pick "Webcam Link" as the camera in OBS, Zoom, Teams, Google Meet, Discord or your browser.

What you get
- Choose the front or a rear camera, zoom, focus, exposure, ISO, shutter speed and white balance
- Torch and image stabilization
- Your phone microphone as a Windows microphone, with optional voice processing (echo and noise reduction)
- USB or Wi-Fi, switching automatically
- Pair up to four phones, each as its own camera
- The screen can dim while streaming

Private by design
- No account, no ads, no analytics, no servers
- Video and audio go only to your own PC, on your own network or cable, end-to-end encrypted after pairing
- Free and open source

Good to know: Webcam Link keeps a notification while it runs so Android lets it use the camera and microphone with the screen off. Needs Android 10 or later.

## What's new
First release.

## Data safety answers
- Data collected: **none**. Data shared: **none**.
- Basis: camera and microphone data are sent only to the user's own paired PC and are end-to-end encrypted so that nobody else, including the developer, can read them; Google's form says such data need not be disclosed. No analytics, ads, accounts or third-party SDKs (dependencies are AndroidX, Compose, kotlinx.serialization).
- Security practices: data encrypted in transit: yes. Users can request deletion: not applicable (nothing is collected; settings and pairing keys are removed on uninstall or "Forget").
- Privacy policy URL required even though nothing is collected.

## Content rating (IARC) answers
All violence, sexual content, language, controlled substance, gambling, user-interaction and location questions: No. Not child-directed. Expected: Everyone.

## Foreground service declaration text
- Type `camera`: "While the user is streaming, the app keeps the phone camera running to send the picture to the user's own PC (the phone acts as a webcam). The user starts it by opening the app and pairing. If the system interrupts it, the picture on the PC freezes and the user must reopen the app."
- Type `microphone`: "The same stream also sends the phone microphone to the PC when the PC asks for audio."
- Demo video must show: opening the app, granting permissions, pairing, and the stream starting on the PC.

## Assets
- Icon 512x512: `docs/branding/final/play-store-512.png` (ready).
- Feature graphic 1024x500: missing.
- Phone screenshots (2 to 8): recapture on a real phone; the ones in `docs/images/screens` are small.
