# iPhone Cam wire protocol, version 1

This file is the contract between the iPhone app (`ios/`) and the Windows tray app (`windows/`). Both sides
implement exactly this. `protocol/test-vectors.json` holds fixed inputs and outputs both test suites check.

## 1. Transport

- TCP. The **phone listens** on port **41890**; the PC connects.
- Bonjour service type **`_iphonecam._tcp`**, TXT records `v=1`, `id=<phoneId>`, `name=<phone name>`.
- Over USB the PC reaches the same port through usbmux (`Connect` to device port 41890).
- One active PC session per phone. A second PC gets `Error{code:"busy"}` and is closed.

## 2. Framing

Every frame is `u32 big-endian n` followed by `n` bytes of body. `n` ≤ 8 MiB (8 388 608); a larger `n` is a
protocol error and the receiver closes the connection.

- **Plaintext body** (handshake only): `u8 type` ‖ UTF-8 JSON.
- **Encrypted body** (everything after the handshake): AES-256-GCM ciphertext of (`u8 type` ‖ payload),
  followed by the 16-byte tag. So `n` = 1 + payload length + 16.
  - Key: the session key for that direction (§4).
  - Nonce (12 bytes): 4 zero bytes ‖ `u64 big-endian counter`. The counter starts at 0 for each direction of
    each session and goes up by 1 per frame.
  - AAD: the 4-byte length header of this frame.
  - The receiver keeps its own expected counter and rejects any frame that does not open with exactly that
    counter (a bad tag, a replay or a skipped frame closes the connection).

## 3. Message types

| Type | Byte | Direction | Payload |
|---|---|---|---|
| HelloPc | 0x01 | PC → phone | JSON (plaintext) |
| HelloPhone | 0x02 | phone → PC | JSON (plaintext) |
| PairConfirm | 0x03 | both | JSON (plaintext) |
| Error | 0x04 | both | JSON (plaintext before keys exist, encrypted after) |
| Begin | 0x05 | PC → phone | JSON (plaintext) `{"mode":"resume"}` or `{"mode":"pair"}` |
| Video | 0x10 | phone → PC | binary, §6 |
| Audio | 0x11 | phone → PC | binary, §7 |
| State | 0x12 | phone → PC | JSON, §9 |
| Control | 0x13 | PC → phone | JSON, §8 |
| Ping | 0x14 | PC → phone | JSON `{"t": <pc µs>}` |
| Pong | 0x15 | phone → PC | JSON `{"t": <echoed pc µs>, "phoneT": <phone µs>}` |

JSON uses camelCase keys. Receivers ignore unknown keys and unknown `cmd` values, and treat missing optional
keys as "unchanged" (Control) or "unknown" (State).

## 4. Identity, pairing and keys

- **Identity:** each device has one P-256 key-agreement key pair, kept for good (iPhone Keychain; Windows
  DPAPI, current user). Public keys travel as X9.63 uncompressed points (65 bytes, `04 ‖ X ‖ Y`), base64.
- **Device id:** lowercase hex of the first 8 bytes of SHA-256(public key) (16 hex characters). A receiver
  checks that the `phoneId`/`pcId` it was sent matches the `pub` it was sent; a mismatch is `Error{code:"identity"}`.
- **Handshake:**
  1. PC sends `HelloPc {v:1, pcId, pcName, nonce, pub}`. `nonce` = 16 random bytes, base64.
  2. Phone answers `HelloPhone {v:1, sender:"ios" | "android", phoneId, phoneName, model, appVersion, nonce, pub, paired}`.
     `sender` is `"ios"` or `"android"` (informational: the PC may adapt wording, never behaviour).
     `paired` = the phone holds a pair key for this `pcId`. A phone with an active session answers
     `Error{code:"busy"}` instead; a `v` other than 1 gets `Error{code:"version"}`. Both then close.
  3. The **PC decides** and sends plaintext `Begin {mode}`: `"resume"` when it holds a pair key for
     `phoneId` **and** `paired` was true, otherwise `"pair"`. The phone sends nothing after HelloPhone until
     Begin arrives. (A phone that still has a key for a PC that lost its own therefore pairs again instead of
     waiting for frames it can't read.) `resume` from a phone's view without a key for that PC →
     `Error{code:"identity"}` and close.
     **Resume:** both switch to encrypted frames immediately with session keys from §4 "Session keys". The
     phone's first encrypted frame is a State, the PC's first is a Ping. If the first frame fails to open,
     the side closes and reports "pairing no longer valid" (the PC then deletes its key and the next
     connection pairs again).
  4. **Pairing** (`Begin {mode:"pair"}`): both compute
     `Z` = ECDH(own private, peer public) (32-byte x-coordinate) and show
     `code` = (`u32 BE` of SHA-256(phonePub ‖ pcPub)[0..4]) mod 1 000 000, zero-padded to 6 digits.
     Each side shows "Pair with <name>? Code 123456" with Pair / Cancel and sends `PairConfirm {ok}` when its
     user answers. A side that has sent `ok:true` and received `ok:true` derives
     `PairKey` = HKDF-SHA256(ikm = Z, salt = ASCII "iphonecam-pair-v1", info = phonePub ‖ pcPub, 32 bytes),
     stores it (replacing any old key for that peer) and switches to encrypted frames as in step 3.
     Any `ok:false`, or 60 s without an answer: send `Error{code:"pair_rejected"}` and close. Both sides
     start their 60 s clock at Begin (the PC when it sends it, the phone when it receives it); nothing before Begin
     (HelloPc/HelloPhone, a slow user on the PC) counts against it.
- **Session keys:** with `nonceC` = the PC's 16 nonce bytes and `nonceP` = the phone's,
  - `keyC2P` = HKDF-SHA256(ikm = PairKey, salt = nonceC ‖ nonceP, info = ASCII "c2p", 32 bytes)
  - `keyP2C` = HKDF-SHA256(ikm = PairKey, salt = nonceC ‖ nonceP, info = ASCII "p2c", 32 bytes)

## 5. Liveness and clocks

- The PC sends Ping every 1 s. The phone answers each with Pong. The phone sends State every 2 s and on
  every change.
- Either side closes the connection after **3 s** without receiving any frame.
- **Phone clock:** any monotonic clock in microseconds, as long as it is the **same one** for Video `ptsUs`,
  Audio `ptsUs` and Pong `phoneT`. It need not relate to wall time or start at 0. iOS uses the host time clock
  (`CMClockGetHostTimeClock()`, what AVFoundation stamps capture buffers with); Android should use
  `SystemClock.elapsedRealtimeNanos() / 1000` (or the camera/audio timestamps converted to that timebase).
- The PC estimates `offset = phoneT − (t + rtt/2)` from each Pong and keeps the one with the smallest rtt in
  the last 10 s. Glass-to-glass delay estimate = PC receive time − (ptsUs − offset).

## 6. Video payload

`u64 BE ptsUs` ‖ `u8 flags` ‖ Annex-B access unit (start codes `00 00 00 01`).

- flags: bit 0 = keyframe, bit 1 = HEVC (else H.264), bit 2 = 10-bit (reserved for stage 2; always 0 now).
- Parameter sets (VPS/SPS/PPS for HEVC, SPS/PPS for H.264) come inline at the start of every keyframe.
- A keyframe every 2 s and right after `Control{"cmd":"keyframe"}`, a format change or a lens change.
- No B-frames: decode order = display order.

## 7. Audio payload

`u64 BE ptsUs` ‖ `u8 channels` ‖ PCM signed 16-bit little-endian, 48 000 Hz, interleaved, 480 frames
(10 ms) per packet. Audio is sent only while the session has demand (§8 `demand`) or the PC asked for
mic with `{"cmd":"mic","on":true}`.

## 8. Control (PC → phone)

`{"cmd": "<name>", ...fields}`. One command per message.

| cmd | Fields | Meaning |
|---|---|---|
| `demand` | `on` bool | Camera (and audio) runs only while on. Default off at session start. |
| `mic` | `on` bool | Send audio even without video demand (PC mic use). Default off. |
| `format` | `w`, `h`, `fps` | Wanted landscape format; the phone picks the closest it can do. |
| `lens` | `id`: one of the ids in State `lenses` | Switch camera. Ids are opaque strings chosen by the phone (iOS happens to use `ultra`/`wide`/`tele`/`front`; Android may use camera ids); the PC only echoes ids it was given. |
| `zoom` | `factor` (number) | `videoZoomFactor` of the current lens. |
| `focus` | `mode`: `auto` / `locked` / `manual` / `point`; `position` 0–1 (manual); `x`,`y` 0–1 (point) | `position` 0 = nearest focus … 1 = farthest, mapped linearly onto the device's own focus range (iOS `lensPosition` is already 0 near … 1 far; Android maps to `LENS_FOCUS_DISTANCE` from the minimum focus distance to infinity). |
| `exposure` | `mode`: `auto` / `locked` / `manual` / `point`; `bias` (EV); `iso`; `shutterUs`; `x`,`y` (point) | |
| `whiteBalance` | `mode`: `auto` / `locked` / `manual`; `kelvin` (manual) | |
| `stabilization` | `on` bool | Standard stabilization (adds a little delay). Default off. |
| `torch` | `on` bool; `level` 0–1 | |
| `mirror` | `on` bool | Mirror the sent picture. Default off. |
| `orientation` | `mode`: `landscape` / `landscapeFlipped` / `portrait` / `auto` | Picture rotation. Default `auto` (follows how the phone is held; portrait pictures are pillarboxed by the PC). |
| `bitrate` | `mbps` number, 0 = automatic | A wish: the encoder may clamp it to what it supports; State `bitrateMbps` reports the value actually used. |
| `keyframe` | — | Send a keyframe now. |
| `voiceProcessing` | `on` bool | iOS voice processing (noise/echo suppression). Default off = raw mic. |
| `record` | `on` bool; `codec`: `hevc` / `prores` / `hevcHdr` | Record on the phone to Photos while streaming. |
| `effect` | `blur` 0–1 (0 = off) | Background blur on the phone (person segmentation). |
| `screenDim` | `on` bool | Dim the phone screen after 30 s untouched. Default on. |

## 9. State (phone → PC)

Every key is optional, and **a missing key means "not supported"**: the PC hides that control (for example no `torch` key = no torch button, no `exposure` = no exposure controls). Keys the PC does not know are ignored. Example:

```json
{
  "appVersion": "0.1.0",
  "streaming": true,
  "codec": "hevc",
  "lenses": [{"id":"ultra","name":"Ultra Wide","minZoom":1,"maxZoom":4},
             {"id":"wide","name":"Wide","minZoom":1,"maxZoom":10},
             {"id":"tele","name":"5x Telephoto","minZoom":1,"maxZoom":5},
             {"id":"front","name":"Front","minZoom":1,"maxZoom":4}],
  "activeLens": "wide",
  "formats": [{"w":1280,"h":720,"fps":30},{"w":1920,"h":1080,"fps":30},{"w":1920,"h":1080,"fps":60},
              {"w":3840,"h":2160,"fps":30},{"w":3840,"h":2160,"fps":60}],
  "activeFormat": {"w":1920,"h":1080,"fps":60},
  "sentSize": {"w":1920,"h":1080},
  "bitrateMbps": 12,
  "zoom": 1.0,
  "focus": {"mode":"auto","position":0.42},
  "exposure": {"mode":"auto","bias":0,"iso":125,"shutterUs":8333,"minIso":50,"maxIso":2304,
               "minShutterUs":20,"maxShutterUs":33333,"minBias":-8,"maxBias":8},
  "whiteBalance": {"mode":"auto","kelvin":5200},
  "stabilization": false,
  "torch": {"on":false,"available":true},
  "mirror": false,
  "orientation": "auto",
  "voiceProcessing": false,
  "mic": {"channels":1},
  "recording": {"on":false,"codec":"hevc","seconds":0},
  "effect": {"blur":0},
  "thermal": "nominal",
  "battery": 0.8,
  "charging": true,
  "paused": false,
  "stepDown": {"from":{"w":3840,"h":2160,"fps":60},"to":{"w":3840,"h":2160,"fps":30},"reason":"thermal serious"}
}
```

- **Lenses:** `id` is an opaque string. A phone with one combined multi-camera exposes the zoom stops (for example 0.5x / 1x / 5x) as separate lenses only if it can actually switch to each of them; otherwise it lists the one lens and a wider `minZoom`/`maxZoom`. `minZoom`/`maxZoom` are the `zoom` command's range for that lens.
- `sentSize` is the pixel size of the Video frames actually sent (portrait orientation swaps it).
- `paused` = the app is leaving the foreground; iOS stops the camera next. Sent before suspension.
- `thermal`: `nominal` / `fair` / `serious` / `critical`. Step-down policy (phone side, never steps up by
  itself): at `serious` 4K60 → 4K30, 4K30 → 1080p30, 1080p60 → 1080p30; at `critical` the camera stops and
  `paused` is true with `stepDown.reason` = "thermal critical".

## 10. Errors

`Error {code, text}`. Codes: `busy`, `version`, `identity`, `pair_rejected`, `protocol`, `internal`.
