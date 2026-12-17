# Frame channel v1: tray app ⇄ virtual camera source

How decoded frames get from the tray app (`IPhoneCam.Tray.exe`, the user's session) into the media source DLL
that the Windows Frame Server loads (session 0, LOCAL SERVICE; the Frame Server Monitor loads it too, as
LOCAL SYSTEM).

## Slots and names
- Up to **4 virtual cameras** (one per paired phone). Slot `n` = 0..3.
- Each slot has its own COM class id; all four point at the same DLL. The class factory maps CLSID → slot.
  - Slot 0 `{6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D00}`
  - Slot 1 `{6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D01}`
  - Slot 2 `{6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D02}`
  - Slot 3 `{6E1B3A10-6C1F-4E5B-9A61-1C0A5B7E2D03}`
- Shared memory section name: `Global\IPhoneCam.Slot{n}.v1`.
  - **The source creates it** (`CreateFileMapping`, pagefile-backed): a normal user process cannot create
    `Global\` objects (no `SeCreateGlobalPrivilege`; verified on BOBBY), the Frame Server can.
    DACL (SDDL): `D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GRGW;;;IU)(A;;GRGW;;;AU)`.
  - If `Global\` creation fails with access denied (in-process tests, no Frame Server), the source uses
    `Local\IPhoneCam.Slot{n}.v1` instead. The writer tries `Global\` first, then `Local\`.
  - The writer only **opens** it (`OpenFileMapping`, read+write), polling every 250 ms until it exists.
    It keeps its handle open, so the section survives while either side holds it.

## Layout (little-endian)
Total size = 4096 + 3 × (64 + 3840 × 2160 × 3 / 2) bytes.

Header (first 4096 bytes):

| Offset | Type | Field | Written by |
|---|---|---|---|
| 0 | u32 | magic `0x46435049` ("IPCF") | source |
| 4 | u32 | version = 1 | source |
| 8 | u32 | maxWidth = 3840 | source |
| 12 | u32 | maxHeight = 2160 | source |
| 16 | u64 | writerHeartbeatUs | writer, at least every 250 ms |
| 24 | u32 | writerState: 0 none, 1 live, 2 paused, 3 disconnected, 4 connecting | writer |
| 28 | u32 | latestSlot (0..2) | writer |
| 32 | u64 | latestSeq (even seq of the newest complete frame; 0 = none yet) | writer |
| 40 | u32 | demandWidth | source |
| 44 | u32 | demandHeight | source |
| 48 | u32 | demandFpsNum | source |
| 52 | u32 | demandFpsDen | source |
| 56 | u64 | demandHeartbeatUs (while a consumer streams: every RequestSample, at least every 250 ms) | source |
| 64 | char16[128] | statusText (UTF-16, NUL-terminated; card text for paused/connecting) | writer |
| 320 | char16[64] | deviceName (UTF-16, NUL-terminated; e.g. "My iPhone") | writer |

Slot `i` starts at `4096 + i × (64 + 3840 × 2160 × 3 / 2)`. Slot header (64 bytes), then the NV12 image:

| Offset | Type | Field |
|---|---|---|
| 0 | u64 | seq: odd while being written, even when complete (seqlock) |
| 8 | u32 | width |
| 12 | u32 | height |
| 16 | u32 | stride (bytes per Y row; UV plane follows the Y plane at stride × height) |
| 20 | u32 | format: 1 = NV12 |
| 24 | u64 | ptsUs (writer QPC µs when written) |
| 32 | u64 | frameNumber |

## Clock
All `…Us` values are QPC microseconds: `Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency`
(system-wide, same in every process).

## Rules
- **Writer** (tray): slot = (latestSlot + 1) % 3. Store seq = 2k+1 (Volatile/Interlocked, release), copy the
  image, fill the header fields, store seq = 2k+2, then latestSlot and latestSeq. k is a writer-local counter.
- **Reader** (source): read latestSlot/latestSeq; s1 = slot.seq; skip if odd; copy; s2 = slot.seq; if
  s1 ≠ s2 the copy is torn: use the previous frame instead.
- **Demand:** a consumer app is streaming when demandHeartbeatUs is younger than 2 s. The writer then asks
  the phone for demandWidth × demandHeight @ demandFpsNum/demandFpsDen and writes frames of exactly that size
  (scaling/letterboxing itself). If a frame of another size arrives anyway, the source scales it to the
  output size on the CPU.
- **Writer liveness:** writerHeartbeatUs older than 1 s means the tray app is gone: the source shows the
  "Connect your iPhone" card.
- **Cards** (drawn by the source at the output size; the only frozen frame is the ≤ 2 s hold below):
  - none / disconnected / stale writer → "Connect your iPhone" + small line "Open iPhone Cam on the phone and
    the iPhone Cam app on this PC".
  - connecting → "Connecting to <deviceName>…"
  - paused → statusText (default "iPhone Cam is paused on the phone — open the app to continue").
  - live with no frame yet in this stream → "Starting camera on <deviceName>…" ("Starting camera…" if unnamed).
  - live, video already shown, newest frame 1–2 s old → keep showing that frame; older → the Starting card.
