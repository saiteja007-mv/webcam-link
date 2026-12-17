# iPhone Cam: use the iPhone 16 Pro as a Windows camera and mic

Status: design approved for stage 1, 2026-12-15 (Saiteja: "Good", plus build everything on the old non-goals list:
see Roadmap). Nothing built yet. "iPhone Cam" is a working name (my call; rename freely).

## Why
Saiteja records and streams (YouTube) on Windows (BOBBY) and owns an iPhone 16 Pro whose camera is far better than any
webcam. Apple's Continuity Camera is Mac-only. Camo, iVCam and FineCam exist, but he wants his own app because:
- **free, no limits**: no watermark, no resolution cap, no subscription;
- **pro image quality**: 4K, lens choice, manual focus/exposure/white balance;
- **own it / privacy**: his code, nothing goes through a third party or the internet.

## What it is
Two apps that pair once and then just work:
- **iPhone app**: captures camera + mic, encodes on the phone's hardware, sends to the PC over a USB cable or Wi-Fi.
- **Windows tray app**: receives, decodes on the GPU, and presents the phone as a **real camera ("iPhone Cam") and a
  microphone that every Windows app sees**: OBS, Zoom, Teams, Discord, browsers, the Windows Camera app. OBS is not
  required.

## Roadmap (decided 2026-12-15: core first; free for everyone; Mac when a Mac exists)
Each stage ships something usable before the next starts. Stages 2-5 get their own short design pass when reached.
1. **Core** (this document): iPhone -> Windows camera + mic, USB/Wi-Fi, pro image controls.
2. **Pro features:**
   - HDR / Apple Log to Windows: 10-bit HEVC (HLG / Log) into **our own OBS source plugin** (P010, Rec.2100) for HDR
     recording and YouTube HDR; the "iPhone Cam" webcam stays SDR because Zoom/Teams/browsers can't take HDR. Log
     gets a LUT on the PC (preview/conversion).
   - Recording on the phone: full-quality ProRes / Log / HDR to the phone or a USB-C SSD while the live stream
     continues; files copy to the PC afterwards. ProRes is not streamed live (4K is ~700 Mbit/s).
   - Background blur and effects on the phone (Apple person segmentation: blur, background replace, colour looks),
     so every app gets them.
   - Multiple phones: one virtual camera (and mic) per phone, named after the phone.
3. **Android sender**: an Android app speaking the same protocol (test phone: realme RMX3085).
4. **Public release, free for everyone:** App Store (upload from Windows via the App Store Connect API; verify App
   Review accepts an xtool-built app before relying on it), signed Windows installer (code-signing certificate so
   SmartScreen doesn't warn), first-run setup that installs Apple's USB service and VB-CABLE (check VB-CABLE's
   distribution licence), privacy policy. No payments, no accounts, no analytics.
5. **Mac receiver**: when a Mac is available to build and test (iPhone -> Mac is already free via Continuity Camera,
   so this is mainly for Android phones and other users).

**What stage 1 must already respect** so later stages don't need a rewrite: a versioned protocol that carries
formats, 10-bit, several streams and a sender type (iPhone/Android); nothing that only works on BOBBY in the product
(the WSL USB route is a dev convenience; other users get Apple's USB service, route 1); App Store rules on the iPhone
app (public APIs only, permission texts, Local Network permission); one virtual camera per paired phone in the
Windows design.

## Goals (stage 1)
- Shows up as a camera in every Windows app (decided: "any Windows app").
- USB and Wi-Fi, switching automatically (decided). USB is the default when the cable is in.
- Video + iPhone mic, in sync (decided).
- Image controls: rear lenses 0.5x / 1x / 5x and front; 720p30, 1080p30/60, 4K30 (4K60 if it holds up); zoom; focus
  (auto/tap/manual), exposure (auto/bias/manual ISO+shutter), white balance (auto/locked/temperature); stabilization
  on/off; torch; mirror. Controllable from the phone and from the tray app.
- Proposed targets (my calls, to be measured): glass-to-glass delay ≤ 100 ms over USB and ≤ 200 ms over Wi-Fi at
  1080p60; audio within ±40 ms of video; 1 hour at 1080p60 without the phone throttling to a stop.

## Not in stage 1
- Everything in Roadmap stages 2-5.
- Capture while the iPhone app is in the background (iOS stops the camera; the third-party background-camera
  entitlement needs Apple approval). The app stays in the foreground. Not planned in any stage.

## Anti-goals (a failure even if it "works")
- Any watermark, cap, account, cloud relay or internet dependency.
- Anyone else on the Wi-Fi can watch or hear the stream: the stream must be paired and encrypted.
- Silent failures: a frozen frame that looks live. When the phone is gone or paused, the camera shows a clear
  "iPhone not connected / paused" card.
- An unattended phone overheating: the app steps quality down before iOS forces it.
- Breaking the existing iPhone app build/install workflow (xtool via WSL) for good.

## Constraints and facts found
- No Mac. iPhone apps build with **xtool on BOBBY's WSL** and install from there (skill `iphone-app-builder`). The
  paid Apple Developer membership (bought Oct 2026) gives 1-year signing and no 3-app cap.
- BOBBY: Windows 11 build 26300, RTX 5070 Ti Laptop + Intel iGPU, .NET 10 SDK, **HEVC Video Extension installed**
  (GPU HEVC decode available), Voicemeeter (VB-Audio VAIO) installed.
- Windows 11 has an official virtual-camera API, **`MFCreateVirtualCamera`** (Media Foundation). Open samples:
  `microsoft/Windows-Camera` VirtualCamera, `smourier/VCamSample` (C++), `smourier/VCamNetSample` (.NET 10 AOT),
  `igorfyago/CatCam` (Android tablet over USB -> H.264 -> shared memory -> virtual camera + VB-Cable mic; closest
  prior art).
- The virtual camera's media source is a COM DLL loaded by the Windows **Frame Server** service (another process and
  account), so frames must cross processes (shared memory + event with an explicit security descriptor).
- **USB on Windows today:** Apple's USB link service (Apple Mobile Device Service, usbmuxd on 127.0.0.1:27015) is NOT
  present on BOBBY (the Store "Apple Devices" app is installed but registered no service). The iPhone is bound to
  **usbipd** for WSL, where a **patched usbmuxd** already works (used by xtool). While the phone is attached to WSL,
  Windows cannot talk to it over USB directly.
- iOS stops the camera when the app leaves the foreground or the screen locks: the app must keep the screen awake
  (and may dim it).

## Approaches considered
- **A. Own app on both ends** (chosen): iPhone app -> own stream protocol -> USB or Wi-Fi -> Windows tray app ->
  Windows 11 virtual camera + virtual mic. Only option that meets "any Windows app" + USB + fully own code. Most work.
- **B. iPhone streams SRT into OBS**, OBS's virtual camera feeds others: least code, but OBS must run, higher delay
  (~150-300 ms), mic reaches OBS only. Kept as a mental model for milestone 1 (prove the stream before the camera).
- **C. NDI** with NDI's free Windows tools: little Windows code, but proprietary SDK/licence, Wi-Fi only, heavy
  bandwidth. Against "own it". Dropped.

## How it works (A)
```
iPhone app                                   Windows tray app                         Windows apps
AVCaptureSession (lens, format, controls)    receive + decrypt                        Zoom / Teams / OBS /
 -> VideoToolbox HEVC (H.264 fallback),      -> Media Foundation decode (GPU) -> NV12  browser / Camera app
    real-time, low-latency, no B-frames      -> shared memory ring ---------------->  "iPhone Cam" virtual camera
 -> mic: 48 kHz PCM                          -> audio render to a virtual cable ---->  mic ("CABLE Output"/Voicemeeter)
 -> framed + encrypted, timestamps           <- control: lens/format/focus/...
 listens on TCP; Bonjour on Wi-Fi            connects via USB tunnel or Wi-Fi
```
- **Who connects:** the phone listens on one TCP port; the PC connects (this is what the USB tunnel supports).
  Wi-Fi discovery by Bonjour; the PC remembers the last address too.
- **USB route** (decided: build and measure both in milestone 2, keep the better one): (1) Apple Mobile Device Service
  on Windows (installing Apple's iTunes/AMDS is approved; the tray app speaks the usbmux protocol to 127.0.0.1:27015),
  or (2) reuse the working WSL path (phone attached to WSL, patched usbmuxd, a port forward from WSL to Windows).
  Route (1) needs the phone detached from WSL while used as a camera, so it needs a one-click "camera mode / build
  mode" switch; route (2) needs WSL running. Keep the one with lower delay and fewer moving parts. If neither performs
  well enough, **stage 1 ships Wi-Fi only** (decided) and USB continues after (the public release in stage 4 needs
  route 1 working).
- **Delay targets are goals, not pass/fail** (my call): if missed, trade down in this order: smaller buffers, H.264
  instead of HEVC, 1080p30; always report the measured numbers.
- **Pairing and encryption:** first connection shows a 6-digit code on the phone; typed into the tray app, it derives a
  shared key (stored in the iPhone Keychain and Windows DPAPI). Every packet is authenticated and encrypted
  (e.g. AES-GCM). USB uses the same.
- **Formats:** the virtual camera offers a fixed list (720p30, 1080p30, 1080p60, 2160p30; NV12, and MJPG/YUY2 only if an
  app needs it). The app that opens the camera picks one; the tray app asks the phone for the matching capture format
  and scales only when it must.
- **Not connected / paused:** the camera keeps delivering frames: a "connect your iPhone" or "iPhone paused" card, so
  apps never freeze or error.
- **Camera on demand** (my call, from CatCam): the iPhone app stays open but its camera turns on only while a Windows
  app is pulling frames (or the tray preview is open) and off 5 s after the last one lets go: less heat, and the
  camera isn't watching the room when nobody uses it.
- **Phone side care:** screen stays on and dims after 30 s; thermal state watched (serious -> 4K60 to 4K30 to 1080p,
  shown on both sides; critical -> pause with a message); battery and thermal shown in the tray app.
- **Mic:** PCM rendered into **VB-CABLE** (free; install approved), so apps see the mic "CABLE Output" whether or not
  Voicemeeter runs. The output device stays a setting (Voicemeeter VAIO as the alternative). A custom audio driver of
  our own is out (Windows needs paid kernel-driver signing). Raw 48 kHz audio by default (best for recordings), with a
  toggle for iOS voice processing (echo/noise suppression for calls) (my call).
- **Windows apps' camera lifetime:** a Session virtual camera (exists while the tray app runs, no admin), tray app
  starts at login. A System-lifetime camera is the fallback if Session proves unreliable.

## Milestones
1. **Stream works:** iPhone app streams 1080p60 to a preview window in the tray app over Wi-Fi, paired and encrypted;
   delay measured with the phone's test pattern (moving timecode + beep).
2. **USB:** chosen USB route works; USB preferred, automatic fallback to Wi-Fi and back.
3. **Every app sees it:** "iPhone Cam" in the Windows Camera app, OBS, Teams/Zoom and Chrome; not-connected card.
4. **Mic:** iPhone mic as a Windows microphone, in sync (±40 ms with the test pattern beep).
5. **Pro controls:** lenses, 4K, zoom, focus, exposure, white balance, stabilization, torch, mirror from both sides;
   thermal step-down; screen dim.
6. **Daily driver:** start at login, reconnect without touching anything, settings remembered, 1-hour soak test.

## Left to the builder
Windows language (C# .NET 10 following VCamNetSample, or C++ following VCamSample; one language for both Windows
parts), UI framework, stream framing and port numbers, cipher details, decoder wiring, bitrates per format, iPhone app
structure, how the "camera mode / build mode" switch works if route (1) wins, test tooling.
