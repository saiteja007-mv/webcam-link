<div align="center">

<img src="docs/images/logo.png" width="112" height="112" alt="Webcam Link logo" />

# Webcam Link

**Your phone, as a pro webcam and mic for every Windows app.**

Free and open source. No watermark, no account, no cloud.

[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-FF5A4D?style=flat-square)](LICENSE)
![Status: beta](https://img.shields.io/badge/status-beta-14161F?style=flat-square)
![Windows 11](https://img.shields.io/badge/Windows-11-14161F?style=flat-square)
![iPhone](https://img.shields.io/badge/iPhone-iOS%2026%2B-14161F?style=flat-square)
![Android](https://img.shields.io/badge/Android-10%2B-14161F?style=flat-square)

[Download](#download) · [Features](#features) · [How it works](#how-it-works) · [Compare](#how-it-compares) · [Build from source](CONTRIBUTING.md)

<img src="docs/images/hero.png" alt="A phone on a tripod streaming live video to a laptop video call" width="860" />

![Preview of the Webcam Link launch video](docs/images/launch-preview.gif)

https://github.com/user-attachments/assets/d15c0656-b129-47ea-a275-b5ce1b0e3004

</div>

---

Webcam Link turns the camera you already carry into a sharp, low-latency webcam. Plug your phone in or use Wi-Fi,
and it shows up as a real camera and microphone in OBS, Zoom, Teams, Google Meet, Discord, your browser and every
other Windows app. Several phones at once? Each one becomes its own camera.

> [!NOTE]
> **Beta.** Webcam Link works end to end and is tested daily, but there is no public release yet. Store listings
> and the Windows installer download arrive with the first release. Until then you can
> [build it from source](CONTRIBUTING.md).

## Features

<table>
<tr>
<td width="50%" valign="top">
<img src="docs/images/feature-pro.png" alt="" width="220" />

### Pro image, free

Up to 4K, lens switching (ultra-wide, wide, telephoto, front), manual focus, exposure, ISO, shutter and white
balance, all controllable from the phone or the PC. No watermark and no paid tier.

</td>
<td width="50%" valign="top">
<img src="docs/images/feature-multicam.png" alt="" width="220" />

### Multi-camera

Pair up to four phones. Each appears as its own Windows camera (Webcam Link, Webcam Link 2, …), so you can build a
multi-angle scene in OBS.

</td>
</tr>
<tr>
<td width="50%" valign="top">
<img src="docs/images/feature-usb-wifi.png" alt="" width="220" />

### USB or Wi-Fi

USB for the lowest delay and a charging phone, Wi-Fi when you want to move around. Webcam Link switches between
them automatically and reconnects on its own.

</td>
<td width="50%" valign="top">
<img src="docs/images/feature-private.png" alt="" width="220" />

### Private by design

Phone and PC pair once with a 6-digit code. Everything after that is end-to-end encrypted on your own network or
cable. No account, no servers, no analytics.

</td>
</tr>
</table>

**Also:** phone microphone as a Windows microphone · torch · background blur and recording a clean copy on the phone (iPhone) ·
works in every app at once · automatic quality step-down when the phone gets hot · 40 camera filters in tabs (CRT, VHS, camcorder, CCTV, Game Boy, ASCII, hologram, sketch and more) plus your own .cube LUTs ·
starts with Windows.

## Screenshots

<div align="center">
<img src="docs/images/screens/windows-app.png" alt="The Webcam Link Windows app with a live preview and camera controls" width="860" />
<br/><br/>
<img src="docs/images/screens/android-landscape.png" alt="Webcam Link on Android in landscape, streaming over USB" width="860" />
<br/><br/>
<img src="docs/images/screens/android-pairing.png" alt="Pairing a phone: both screens show the same 6-digit code" height="420" />
&nbsp;&nbsp;
<img src="docs/images/screens/android-streaming.png" alt="Webcam Link on Android while streaming over Wi-Fi" height="420" />
<br/><sub>Real screenshots: Windows 11 + a realme 8 (Android 13).</sub>
</div>

## Download

| Platform | Get it | Status |
|---|---|---|
| **Windows 11** (x64) | Installer from [GitHub Releases](https://github.com/saiteja007-mv/webcam-link/releases) | Coming with the first release |
| **iPhone** (iOS 26+) | App Store | Coming soon |
| **Android** (10+) | Google Play | Coming soon |

**For the microphone:** Windows has no built-in way for an app to add a microphone, so Webcam Link plays the phone's
mic into the free [VB-CABLE](https://vb-audio.com/Cable/) virtual audio device. The installer points you to it if it
is missing.

**For USB:** iPhone needs Apple's **Apple Devices** app (Microsoft Store) or iTunes. Android needs
**USB debugging** turned on and Google's free platform-tools. Wi-Fi needs nothing extra. Details:
[docs/USB.md](docs/USB.md).

## Quick start

1. **Install** Webcam Link on Windows and on your phone.
2. **Connect:** open both apps on the same Wi-Fi, or plug the phone in. The phone appears in the Windows app.
3. **Pair:** check that both screens show the same 6-digit code and tap **Pair**. You only do this once.
4. **Use it:** pick **Webcam Link** as the camera and **CABLE Output** as the microphone in OBS, Zoom, Teams or
   your browser.

## How it works

```mermaid
flowchart LR
    P["📱 Phone app<br/>iPhone or Android"] -- "USB" --> W["Webcam Link<br/>for Windows"]
    P -- "Wi-Fi" --> W
    W --> C["Webcam Link<br/>camera"]
    W --> M["CABLE Output<br/>microphone"]
    C --> A["OBS · Zoom · Teams · Meet · Browser"]
    M --> A
    style W fill:#FF5A4D,stroke:#14161F,color:#fff
    style P fill:#14161F,stroke:#14161F,color:#fff
    style C fill:#FFF4E8,stroke:#14161F,color:#14161F
    style M fill:#FFF4E8,stroke:#14161F,color:#14161F
    style A fill:#FFF4E8,stroke:#14161F,color:#14161F
```

- The **phone app** captures video with the hardware encoder (HEVC, or H.264 where HEVC isn't available) and audio
  as 48 kHz PCM, and serves them over an encrypted channel (P-256 key agreement, AES-256-GCM).
- The **Windows app** finds the phone (Bonjour on Wi-Fi, Apple's USB service or adb on USB), decodes the video with
  Windows' own decoder and hands frames to a **Windows 11 virtual camera** through shared memory. Apps see a
  normal camera; the phone only streams while an app is actually using it.
- The wire protocol is documented in [docs/PROTOCOL.md](docs/PROTOCOL.md) and shared by all three apps, with common
  test vectors.

## How it compares

| | **Webcam Link** | Camo | iVCam | DroidCam | Iriun |
|---|---|---|---|---|---|
| Phones | iOS, Android | iOS, Android | iOS, Android | iOS, Android | iOS, Android |
| Computers | Windows | Windows, macOS | Windows | Windows, Linux | Windows, macOS, Linux |
| Free resolution | **Up to 4K** | 720p | 640×480 after trial | 640×480 | Up to 4K |
| Watermark on free | **No** | No | Yes | On HD | Yes |
| Several phones at once | **Up to 4, free** | Yes (tier not stated) | Yes (tier not stated) | Via OBS plugin | — |
| USB | Yes | Yes | Yes | Yes | Android |
| Phone mic as PC mic | Yes | Yes | Yes | Yes | Android |
| Open source | **Yes (GPL-3.0)** | — | — | — | — |
| Price | **Free** | Free / Pro $74.99 per year | Paid license | Free / Pro | Free / Pro |

"—" means the vendor doesn't say. Every cell above is sourced from the vendor's own site or store listing, checked on
2026-12-16: see [docs/COMPARISON.md](docs/COMPARISON.md) for the links and details. Corrections welcome.

## FAQ

<details>
<summary><b>Does it work with OBS, Zoom, Teams, Meet, Discord?</b></summary>

Yes. Webcam Link registers a real Windows 11 camera, so any app that can use a webcam can use it, several at the same
time.
</details>

<details>
<summary><b>Do I need the internet or an account?</b></summary>

No. Phone and PC talk directly over your Wi-Fi or a USB cable. Nothing leaves your network.
</details>

<details>
<summary><b>What about macOS or Linux?</b></summary>

Not yet. Windows comes first; a macOS version is planned. On a Mac with an iPhone, Apple's Continuity Camera already
covers the basics.
</details>

<details>
<summary><b>Can I keep using my phone while it streams?</b></summary>

On iPhone, iOS stops the camera when the app leaves the screen, so Webcam Link shows a "paused" picture until you come
back. On Android, it keeps streaming in the background where Android allows it, with a notification.
</details>

<details>
<summary><b>Why is the microphone called "CABLE Output"?</b></summary>

That's the name of the VB-CABLE virtual audio device the phone's mic is played into. Webcam Link can't create a
microphone of its own without a signed audio driver.
</details>

## Documentation

- [DESIGN.md](DESIGN.md): goals and architecture decisions
- [docs/PROTOCOL.md](docs/PROTOCOL.md): wire protocol shared by all apps
- [docs/FRAMECHANNEL.md](docs/FRAMECHANNEL.md): Windows app to virtual camera
- [docs/USB.md](docs/USB.md): USB setup and troubleshooting

## Contributing

Bug reports, fixes and new phone support are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) for how to build,
test and send changes.

## License

Webcam Link is free software under the [GNU General Public License v3.0 or later](LICENSE), with an
[additional permission](APPSTORE-EXCEPTION.md) that allows distribution through app stores such as Apple's App Store.

Third-party code keeps its own license: the virtual camera source is forked from
[VCamNetSample](https://github.com/smourier/VCamNetSample) (MIT). "iPhone" is a trademark of Apple Inc. and
"Android" is a trademark of Google LLC; Webcam Link is not affiliated with either.
