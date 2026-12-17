# Windows tray app spec (IPhoneCam.Tray)

The tray app ties the libraries together. It lives at `windows/src/IPhoneCam.Tray` (WPF + WinForms
NotifyIcon, net10.0-windows10.0.22621.0, normal JIT .NET, not AOT). Libraries it uses:

| Library | What it gives |
|---|---|
| IPhoneCam.Protocol | framing, crypto, messages, payload parsing |
| IPhoneCam.Transport | PhoneSession, DpapiPairingStore, UsbmuxClient, BonjourBrowser, RouteSelector, Reconnect, FakePhone |
| IPhoneCam.Media | VideoDecoder, Nv12Image, Scaler, Nv12ToBgra, AudioJitterBuffer, AudioRenderer, AnnexB |
| IPhoneCam.FrameChannel | FrameChannelWriter (opens the section the virtual camera source creates), ChannelState, Demand |
| IPhoneCam.VirtualCamera | VirtualCameraHost (MFCreateVirtualCamera per slot), IsSourceRegistered |

## Behaviour

### Start
- Single instance (named mutex `Local\IPhoneCam.Tray`); a second launch brings the window forward.
- `--minimized` (used by autostart) starts with only the tray icon.
- For every paired phone: start its virtual camera (`VirtualCameraHost(slot, name)`), so apps can pick it even
  before the phone connects (they see the "Connect your iPhone" card). Camera name: "iPhone Cam" for slot 0,
  "iPhone Cam 2" … for the others, unless the user renamed it.
- If `VirtualCameraHost.IsSourceRegistered(slot)` is false, show a banner "Virtual camera not installed — run
  scripts\setup-pc.ps1" and keep everything else working (preview, recording, mic).

### Camera filters
Each phone has one filter plus a 0-100 % strength slider (the "Filter" card; default None, strength 100 %).
The choice is stored per phone id in `settings.json` (`FilterId`, `FilterStrength`) and survives reconnects and restarts.
- **Where it runs:** `PhoneConnection.DeliverFrame`, in place on the decoded NV12 picture (CPU, rows in parallel,
  `IPhoneCam.Media.FrameFilter`), before the frame goes to the frame channel and the preview. So every app (OBS, Zoom,
  Camera) and the preview in the tray show the filtered picture. The status cards drawn by the camera source are not
  filtered. The filter only runs when a consumer or the preview actually wants the frame.
- **Filters (40 + None), in tabs:** the card has category pills (Retro TV, Film, Fun, Clean-up, Creator, Retro screens,
  Sci-fi, Art, My LUTs); the grid shows None plus the tiles of the open tab, which starts on the chosen filter's tab.
  - Retro TV: Old CRT TV, VHS tape, Black & white TV. Film: Vintage film, Sepia, Noir, Teal & orange, Warm, Cool.
    Fun: Glitch, Pixel / 8-bit, Comic, Thermal, Night vision. Clean-up: Enhance, Sharpen, Soft skin, Vignette.
  - Creator: Camcorder (blinking REC dot, battery, time code since the filter was picked, corner marks), CCTV (B&W,
    fisheye, noise, "CAM 01" and the live date and time), Polaroid, Old film projector.
  - Retro screens: Game Boy, ASCII, Matrix code, Halftone newspaper, LED dot wall, Teletext, CGA.
  - Sci-fi: Hologram, Neon edges, Dreamy glow, Ghost trails (history is kept per connection and resets when the size
    changes or the stream stops).
  - Art: Pencil sketch, Oil paint, Duotone, Pop-art 4-up, Tilt-shift, Fisheye, Kaleidoscope.
  - Strength 0 leaves the picture untouched; every filter blends with the original, so the slider is a smooth fade.
    Moving ones take their time from the frame's pts, so a given pts always gives the same picture. On-screen text
    uses a small built-in 5x7 bitmap font (no font rendering per frame).
- **My LUTs:** "Add LUT..." opens a file picker for `.cube` files (3D, size 2 to 65, `DOMAIN_MIN/MAX`, `TITLE`). The file
  is checked, then copied to `%LOCALAPPDATA%\WebcamLink\luts\` (next to `settings.json`); a bad file is refused with the
  reason shown under the tabs. A LUT shows as a tile named by its TITLE or file name; the small x (or right-click) removes it.
  The choice is stored as `FilterId` = `lut:<file name>`. The cube is turned once into a 128x64x64 table of
  YUV deltas on a background thread (until it is ready, and when the file is gone, the picture passes unchanged), so
  per pixel it is one lookup; strength blends with the original. Parser: `IPhoneCam.Media.CubeLut`; library:
  `IPhoneCam.Tray.LutLibrary`.
- **Gallery:** with the preview open and the card unfolded, `PhoneConnection.ThumbnailSource` hands the view model a
  160 px wide copy of the unfiltered picture about every 2 s; only the shown tab's tiles are drawn (on a pool thread),
  each through its filter at 100 %. A tab switch redraws from the last picture at once. Preview off: names only.
- **Speed (Core Ultra 9 275HX, median, machine not otherwise idle):** every new filter is at most 8 ms at 1080p and 25 ms
  at 4K (slowest new ones: CCTV 7.9 / 23, Sketch 6.8 / 24, Oil 7.8 / 14, Tilt-shift 5.5 / 18, Neon 4.4 / 20; most are 2-4 ms at
  1080p). Oil paint is a simplified Kuwahara (one decision per 2x2 or 4x4 block); Tilt-shift blurs a reduced copy.
  The test `Benchmark_every_filter_at_1080p_and_4k` prints the table.

### Per phone: PhoneConnection
One object per phone (up to 4 at once), owning: route watching, the session, decoding, the frame channel,
audio, stats and the virtual camera slot.
1. **Route:** `RouteSelector.WatchAsync(phoneId)` (USB first, Wi-Fi fallback, manual IP). On a route change
   while connected over Wi-Fi, switch to USB; on USB loss, reconnect over Wi-Fi within 3 s.
2. **Session:** `PhoneSession.ConnectAsync`; pairing calls a UI dialog on the dispatcher showing the phone
   name and the 6-digit code with Pair / Cancel. Reconnect with `Reconnect.Delay(attempt)`.
3. **Video:** Video payload → `VideoDecoder` (recreate on codec change) → `Nv12Image`. Then:
   - if the camera has demand: `Scaler.Scale` to the demand size (letterbox) unless already that size →
     `FrameChannelWriter.WriteFrame`.
   - if the preview is open: `Nv12ToBgra` into a WriteableBitmap, at most 30 updates/s.
   - Decode on a dedicated thread; when it falls behind, drop to the next keyframe rather than queue.
4. **Audio:** Audio payload → `AudioJitterBuffer` → `AudioRenderer` on the chosen device (default
   `AudioRenderer.FindDevice("CABLE Input")`). No device → mic off with the note "Install VB-CABLE to use the
   iPhone mic".
5. **Demand loop (every 250 ms):** `FrameChannelWriter.TryOpen(slot)` (null until the source exists),
   `Heartbeat()`, `SetState(...)` (Live while frames flow, Connecting while connecting, Paused when the phone
   says paused, Disconnected otherwise; `SetDeviceName(phone name)`), `ReadDemand()`.
   wanted = demand.Active || previewOpen. On change send `{"cmd":"demand","on":…}`. On a new demand size send
   `{"cmd":"format","w","h","fps"}` (the demanded size/fps; preview-only uses the user's chosen format).
   `{"cmd":"mic","on":true}` while "Use iPhone mic" is on and an output device exists.
6. **State:** keep the latest State; the UI binds to it. Sending a control never waits for its echo; a State
   that arrives does not re-send controls.
7. **Stats:** fps, Mbit/s, dropped frames, glass-to-glass estimate (PC now µs − (ptsUs − clockOffset)), rtt.

### UI
- **Tray icon** with a coloured dot: green = a camera is live, yellow = connected/idle, grey = searching,
  red = error. Menu: Open, one item per phone (connect/disconnect), Start at login (check), Quit.
- **Main window** (dark, clean): left column phones (paired + discovered on Wi-Fi/USB, with Pair / Connect /
  Forget, and "Add by IP"); right column for the selected phone:
  - status line: route (USB / USB via WSL / Wi-Fi), resolution@fps, Mbit/s, delay estimate, phone thermal and
    battery; a step-down notice when the phone lowered quality;
  - Preview toggle and the preview image;
  - controls bound to State: lens, format, zoom, focus (auto / tap-to-focus on the preview / manual slider /
    lock), exposure (auto / bias / manual ISO + shutter / lock), white balance (auto / kelvin / lock),
    stabilization, torch, mirror, orientation, bitrate, background blur, record (codec hevc/prores/hevcHdr),
    voice processing, phone screen dim. Sliders send at most 10 messages/s.
  - mic: "Use iPhone mic" toggle and output device picker (shows "CABLE Input" recommendation).
  - camera name (rename = restart that virtual camera).
- **Settings:** start at login (HKCU Run value "IPhoneCam" = `"<exe>" --minimized`), WSL USB bridge
  (start `wsl.exe -e python3 /mnt/d/Projects/iphone-cam/scripts/wsl-usbmux-forward.py` when on and port
  27015 is closed; dev convenience, off by default for other machines).

### Persistence
`%LOCALAPPDATA%\IPhoneCam\settings.json`: per phone (slot, camera name, last format, lens, control values to
re-apply on connect) and global settings. A corrupt file → defaults (and keep the bad copy as
`settings.json.bad`). Logs: `%LOCALAPPDATA%\IPhoneCam\logs\tray-YYYYMMDD.log`.

### Testability
Put the logic behind small seams so it runs headless: `IFrameSink` (Demand ReadDemand(); WriteFrame;
SetState; Heartbeat) with a FrameChannelWriter adapter and a fake; `IAudioSink`; the dialog callback.
