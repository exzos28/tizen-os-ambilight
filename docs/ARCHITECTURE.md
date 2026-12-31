# Architecture Overview

DIY ambilight for Samsung Tizen TVs. Captures edge colors directly from the TV's video
processor — no HDMI splitter, no external camera.

Ports, packet formats and the HTTP API are documented in [NETWORKING.md](NETWORKING.md);
wiring in [HARDWARE.md](HARDWARE.md).

---

## System diagram

```
┌─────────────────────────────────────────────────────────────┐
│  Samsung Tizen TV                                           │
│                                                             │
│  libvideoenhance.so ─► Capture.cs ─► EdgeFrame ─┬─► Esp32Output    │
│  (HW video engine)      (.NET)                  └─► HyperHdrOutput │
│                                                                    │
│  Service_App.cs — lifecycle, outputs, event log                    │
│  Discovery.cs — finds ESP32s in the background                     │
│  StatusPort.cs — answers the launcher's status requests, commands  │
│  tv/ui — launcher web app (built from tv/app: controls, status)    │
└──────────────────┬───────────────────────────────────┬─────────────┘
                   │ UDP 9001 (same LAN)               │ TCP 19400 (optional)
                   ▼                                   ▼
                                       HyperHDR server — see HYPERHDR.md
┌─────────────────────────────────────────────────────────────┐
│  ESP32                                                      │
│                                                             │
│  UDPReceiver  ──►  LEDController  ──►  WS2811 LED strip     │
│                                                             │
│  DiscoveryResponder  (answers TV broadcast on UDP 9003)     │
│  WebPortal  ──►  Preact app (served from flash)             │
│  NetworkManager  (STA / AP captive-portal fallback)         │
│  OTAManager  (Arduino OTA)                                  │
│  RemoteLogger  (Telnet, port 2323)                          │
└─────────────────────────────────────────────────────────────┘
```

---

## 1. TV service (`tv/service/`)

.NET 6 Tizen background service (`on-boot="true"`). Entry point: `Service_App.cs`.

### Lifecycle

1. Loads the output settings: `res/ambilight.json` (bundled at build time; see
   [Configuration](#4-configuration-reference)), with the ones the launcher saved with
   [`set-outputs`](#commands) over it if there are valid ones. A missing or invalid
   `res/ambilight.json` falls back to ESP32 only.
2. Starts discovery (`Discovery.cs`) in the background: broadcasts `AMBILIGHT_DISCOVER` on
   UDP 9003 and collects **all** replies for 2 s. While nobody is known it retries — 30
   quick attempts, then every 10 s; once hosts are known it re-probes every 30 s, so new
   controllers and IP changes are picked up while streaming. A host is dropped after
   2 minutes without a reply.
3. Starts the enabled outputs and, after 2 s, the captures ([Parallel capture](#parallel-capture):
   the hardware capture `Capture.Run()`, joined by the
   [video plane](#video-plane-capture) when it has no picture; `CaptureSources.cs` runs each on
   its own `CaptureLoop.cs` thread). Capture does **not** wait for discovery — frames go to
   whichever outputs have somewhere to send.
4. If a capture fails with an invalid HW condition, it is retried after 1, 2, 3, 5 and 10 s
   (the video processor is often not ready right after the TV boots), then every 30 s. A capture
   the TV lacks (library or symbols missing) is not retried.
5. AppControl `command=start` (the launcher's *Start*, shown while the service is not
   running) probes for hosts, reconnects HyperHDR and re-initialises capture (re-reading the
   hardware condition) immediately, also ending a pause; `command=stop` exits the service.
   Capture can also be paused and resumed over the message port ([commands](#commands)).
6. Events logged before any log host is known (config, capture init) are queued — up to
   100 — and sent once discovery finds one.
7. Opens the local message port `ambilight.status` (`StatusPort.cs`) for the launcher's
   status and commands — see [TV launcher](#2-tv-launcher-tvui).

### Outputs

Capture hands every frame (`EdgeFrame`: the 14 samples) to each enabled output; no output
can block capture or another output.

| Output | Transport | Runs on | Notes |
|--------|-----------|---------|-------|
| `Esp32Output` | UDP 9001 to every discovered host | capture thread (UDP never blocks) | [Frame format](NETWORKING.md#color-frame-udp-9001) |
| `HyperHdrOutput` | TCP to HyperHDR's FlatBuffers server | own sender + reader threads, one-frame mailbox | Renders a small image (`EdgeImage.cs`), or sends the video's full frame; reply-based liveness, reconnect backoff 1–5 s. See [HYPERHDR.md](HYPERHDR.md) |

HyperHDR's image goes through `HyperHdrFeed.cs` (a mediator): the edges as before, or with
`hyperhdr.fullFrame` the video plane's whole frame downsampled to 160 × 90
(`Nv12Downsampler`, from the same capture call as the edge samples, made only while HyperHDR
is connected). It uses the pictures while they are fresh, switches to them after 0.5 s without
a gap and back to the edges (rendered at 160 × 90 too) at once when they stop, or after 1 s
of black pictures while the hardware capture reports a brighter frame. To have pictures where
the hardware capture works, the video plane is pinned (`CaptureSources.Pin`) while the full
frame is on and HyperHDR is connected: it runs next to the hardware capture and never steps
back; the ESP32 keeps the ranking (hardware first).

Which outputs run can change while the service runs ([`set-outputs`](#commands),
`App.ApplyOutputs`): an output that is turned off is stopped, one that is turned on is
started, and one whose settings stay the same keeps running with its counters and
connection. A HyperHDR output whose target changed is replaced by a new one; the old one is
disposed on a background thread (closing its socket releases its priority in HyperHDR), so
the command's reply doesn't wait for it. Discovery is not affected — it also feeds the event
log, so it keeps running with the ESP32 output off.

### Capture pipeline (`Capture.cs`)

The TV's video processor has a hardware PPI (Pixel Processing Interface) exposed through
`libvideoenhance.so`. It is loaded with `dlopen(RTLD_NOW)` (unresolved dependencies fail at
load time, not on first call) and a failure is logged with the loader's own message. Three
functions are called via P/Invoke:

```c
ppi_ve_get_rgb_measure_condition()   // query HW: block count, block size, screen res, delay
ppi_ve_set_rgb_measure_position()    // set where to measure (x, y in screen coords)
ppi_ve_get_rgb_measure_pixel()       // read average RGB (10-bit) of a block at that position
```

Both `ppi_ve_*` and `ve_*` symbol names are probed to handle firmware differences.

The HW has a limited number of measurement slots (2 on tested hardware). To cover all edge
points, capture batches them and pipelines the next batch's positions:

```
for each batch of N slots:
    1. get_pixel(i) → RGB      for i in [0..N-1]   (positions set in the previous step)
    2. set_position(i, x, y)   for the next batch
    3. sleep(delay)            HW needs time to average pixels
send complete frame via UDP
```

The hardware delay is 20 ms minimum; below that, results are garbage (confirmed by
diagnostics). Frame time ≈ `delay × ceil(totalPoints / slotsPerCycle)`. The delay is 20 ms by
default, longer for the models in `Config.ModelCaptureDelays` (S90C: 35 ms), and can be changed
per TV on [Diagnostics](#diagnostics) ([`set-capture`](#commands)); capture reads it before
every frame, so a new one applies without re-initialising.

**Sample points layout** — clockwise ring, inset `EdgeInsetTopBottomPx` from the top and bottom edges and `EdgeInsetSidePx` from the left and right ones:

```
top:    hCount points  (left → right)
right:  vCount points  (top → bottom)
bottom: hCount points  (right → left)
left:   vCount points  (bottom → top)
```

Defaults: `hCount = 4`, `vCount = 3` → 14 points → 7 batches × 20 ms ≈ 140 ms/frame
(~7 fps; ~4 fps at 35 ms). Raw values are 10-bit and are shifted to 8-bit before sending.

### Parallel capture

Whether a capture gives a picture depends on what is on screen, not only on the TV, so the
service runs its captures side by side and picks per frame whose colors go out
(`CaptureSources.cs`, `FrameArbiter.cs`):

| Capture | Normal video | Protected video, HDCP | Menus, launcher, test pattern | Notes |
|---|---|---|---|---|
| Hardware (`ppi`) | yes | yes | yes | 2022+ models; colors after the TV's picture processing |
| Video plane (`videoPlane`) | yes | no (`-4`) | no (`-1`) | Partner certificate on most TVs; colors before it, BT.601 |
| Screen (`screen`) | yes | unknown | yes, on the AU9000 tested | Only where neither of the others exists; full-range BT.601 |

- **Ranking**: the hardware capture first (it sees everything, with the colors the screen
  shows), the video plane second, the screen capture last (tested on one model).
- **Who runs** (`"captureBackend"` in `res/ambilight.json`): `auto` starts the hardware capture;
  the video plane joins at once on a TV without it (`library` / `symbols`), or after 10 s without
  a hardware picture (not ready as in #60 / #67, every read failing; longer than the retries right
  after boot), and runs next to it. After the hardware capture has been chosen for 30 s the video
  plane steps back (its loop paused, `sources[].state` `waiting`) until it is needed again. A TV
  whose hardware capture starts within 10 s never loads the video plane. The screen capture starts
  only when both are gone from the TV (`library` / `symbols`), never because they have no picture.
  `parallel` starts the hardware capture and the video plane (for measuring), `ppi` / `videoPlane`
  / `screen` only one. Each capture has its own `CaptureLoop` (thread
  `Capture-<name>`, retries, pause / resume) and `CaptureStatus`; one the TV lacks (`library` /
  `symbols`) is not retried, not even on resume.
- **Choice** (`FrameArbiter`): a capture counts while its last picture is younger than its stale
  time (video plane 1 s, which bridges its short gaps during playback; hardware 1.5 s or 3 × its
  frame time). Frames where every read failed (the video plane's "no picture") never count; a
  capture whose run ended drops out at once. Falling back to a worse-ranked capture is
  immediate; moving up needs 500 ms with at least two pictures, so a stray frame can't switch.
  With no capture left the outputs keep the last picture, get black 0.7 s after it, repeated
  every 0.3 s for 2 s, then nothing.
- **Outputs**: frames reach them one at a time, under the arbiter's lock (`Esp32Output.Send` is
  not thread-safe), from a capture thread or the arbiter's 100 ms timer. Nothing goes out while
  paused.
- **Status**: `capture` is the primary capture's state, `backend` its name: the chosen one; with
  none chosen the best-ranked running one (the video plane's *no picture* while the launcher is on
  screen), then the best-ranked one that is retrying; when the TV has none, the best-ranked one
  tried after the hardware capture (on a TV without it, the video plane's error says it needs a
  Partner certificate). `capture.sources[]` lists every capture (`state` with `unavailable`, `chosen`,
  `picture`, …). Diagnostics adds one line per capture to
  the report. The service logs `Resources` (RSS, CPU, chosen capture, the busiest threads) every 30 s.

### Video-plane capture

The software capture (`SecVideoPlane.cs`, `VideoPlaneCapture.cs`, `Nv12EdgeSampler.cs`) for TVs
without the hardware PPI, where `libvideoenhance.so` lacks the `rgb_measure` functions (2021 and
older budget models, e.g. AU7600) or answers with an error:
`secvideo_api_capture_video_main` from `libvideo-capture`, the call Samsung's own Hue Sync code
makes for its software capture, returns the video plane (up to 960×540, NV12) into buffers the
service owns, and the same 14 spots are averaged from it (BT.601 limited range, like Samsung's
conversion) into the same `EdgeFrame`. Experimental: it depends on firmware details confirmed on
a few TVs only ([RESEARCH.md](RESEARCH.md#video-plane-capture-libvideo-capture)).

- **Loading**: the capture implementation needs `libtzcapturec.so`, which the TV refuses to apps
  (EPERM); it is used only for protected video, so the package ships a stub
  (`res/libtzcapturec.so`, every function fails; source and build in `tv/service/native/`) that is
  loaded `RTLD_GLOBAL` first when the system's copy is refused. Each step is logged
  (`VideoPlaneLoad`) and ends up in the failure message.
- **Codes**: `0` a frame (~12 fps); `-1` no picture (menus, the TV's own UI, this launcher; short
  gaps in playback) and `-4` protected video: not failures, reported as frames without a picture
  (one failed read with `lastBadRet` -1 / -4); `-95` the implementation didn't load (`library`);
  50 other errors in a row fail the run (`hardware`) and `CaptureLoop` retries.
- **Needs** a Partner certificate on the TVs reported so far: with a Public one they refuse
  `libvideo-capture` itself. A 2024 QN92D captures with a Public one.
- **Safety**: like the screen capture below (`GuardedSoftwareSource`): guard bands around its
  buffers (a write into one turns it off for good) and a `CrashGuard` (`video-plane.guard`).
- **Full frame**: with `hyperhdr.fullFrame` every frame is also downsampled to a 160 × 90
  `PictureFrame` for HyperHDR ([Outputs](#outputs)).

### Screen capture

The older software capture (`SecScreenCapture.cs`, `ScreenSource` in `NativeCaptureSources.cs`),
contributed for an AU9000 in [#55](https://github.com/exzos28/tizen-os-ambilight/pull/55):
`secvideo_api_capture_screen` from `libsec-video-capture.so.0` returns a 320 × 180 NV12 frame, full
range, of the screen (the AU9000 showed its UI too). It runs through the same loop as the video
plane (`VideoPlaneCapture.Run`, every 120 ms) with its own codes and the same 14 spots
([RESEARCH.md](RESEARCH.md#screen-capture-libsec-video-capture)).

- **When**: only on a TV with neither the hardware capture nor the video plane (`auto`), or forced
  (`"captureBackend": "screen"`; CI builds a `tv-package-screen` test package for PRs). Never in
  `parallel`, next to captures that work. 32-bit ARM only.
- **Codes**: `0` a frame; `-4` protected video (dark, not a failure); format `3` no signal (no
  picture); everything else, `-1` and 4:2:2 / 4:4:4 frames included, an error: 50 in a row fail
  the run (`hardware`) and `CaptureLoop` retries. In the status an error `-1` reads `-1001`, so the
  launcher doesn't take it for *no picture*. The flag at offset 28 is logged when it changes
  (`ScreenFlag`), odd values as `ScreenOdd`.
- **Safety**: every buffer has guard bands; a write into one turns the capture off for good.
  `CrashGuard` (`screen-capture.guard` in the app's data directory) counts an attempt before
  loading and before each run and takes it back when that ends normally, pause and the service's
  own stop included; after 250 calls it forgets them. If the service dies inside one 3 times in a
  row, or a guard band was hit, the capture stays off until the next app version (`library`
  failure saying why).

**Tested hardware** (Samsung 4K TV, Tizen 9.0, SDP platform):

| Parameter        | Value       |
|------------------|-------------|
| Screen           | 3840 × 2160 |
| Block size       | 16 × 16 px  |
| Slots per cycle  | 2           |
| HW delay         | 20 ms       |

### Event log

`SendLog()` posts JSON events (`CaptureStart`, `HwCondition`, `Frame`, `CaptureError`, …)
over HTTP to port 9000 of every discovered host. Only `tools/server.py` listens there;
failures are ignored. The `Runtime` event at startup reports the package version, the .NET
version, the GC mode (see [Memory](#memory)) and the culture. Numbers in events and in the
status are formatted culture-independently (`InvariantCulture`): Tizen sets the process
culture from the TV's region settings.

### Memory

The service starts with the TV and runs all the time, on TVs with little free RAM, so it
avoids memory it doesn't need:

- **GC**: `GCSettings.LatencyMode = Batch`, set at the start of `Main` — full collections
  block instead of running in the background, so there is no background GC thread and no
  extra memory while one runs; with a heap this small the pauses don't matter. Runtime
  options in `Service.csproj` (`InvariantGlobalization`, `ConcurrentGarbageCollection`,
  `TieredCompilation`, …) would have **no effect**: they only go into
  `Service.runtimeconfig.json`, and Tizen's `dotnet-launcher` starts CoreCLR itself with a
  fixed set of properties (often in a pre-started candidate process) without reading it.
  That's also why there is no invariant-globalization mode — ICU is the platform's.
- **Lazy loading**: the event log's `HttpClient` (and `System.Net.Http`) is created only
  once a host is known; `Google.FlatBuffers` is loaded only by `HyperHdrProtocol`, which only
  the HyperHDR output's threads call — so only when HyperHDR is enabled (a CI test checks
  that config parsing and the status JSON don't load it).
- **Per frame**: a still picture reuses the previous `EdgeFrame` instead of allocating a new
  one (a frame is never changed once handed out, since outputs may keep it); the HyperHDR
  sender reuses its image buffer and wait-handle array.

---

## 2. TV launcher (`tv/ui/`)

Preact + TypeScript web app. The source is `tv/app/`; Vite (`npm run build` there) builds it into `tv/ui`, next to
the tracked `config.xml`: one classic deferred script and one stylesheet (`assets/app.js`,
`assets/app.css`) for Chromium M69, the web engine of Tizen 5.5 (2020 TVs), the oldest the app
installs on. `preact` is the only runtime dependency besides two packages linked with `file:`
(no dependencies of their own): [`@ambilight/protocol`](../protocol/README.md#using-ambilightprotocol)
(`packages/protocol`): the wire types, ESP32 setting limits, constants (port names, app IDs),
the ESP32 HTTP client and the service message helpers, all generated from or written against
`protocol/`; and the UI kit [`@ambilight/ui`](../packages/ui/README.md) (`packages/ui`).

The TV is short on memory, so the app stays small: only the current screen is mounted, system
fonts only, no blur, shadows or transitions; the only animations are in the *Test pattern*. The
widget is not preloaded (no `prelaunch.support`), and Back on Home exits it.

`index.html` carries an inline ES5 crash screen that runs before the bundle, so it works even
on a web engine too old to parse it. It collects the errors and unhandled rejections that reach
the window and, once `#app` is empty (the app never rendered, or a render error unmounted it;
also checked 5 s after load), shows them with their stacks, the app version, the user agent and
whether the engine can parse `?.` / `??`, for a photo in a TV report. Errors while the app is on
screen don't show it. Back exits the app from it.

| Path | What |
|---|---|
| `src/App.tsx` | Shell: section rail + the one mounted screen, remote keys, status poll |
| `src/focus.ts` | Focus manager: focusable elements as rows with column positions, explicit neighbours where needed |
| `src/screens/Home.tsx` | Lighting on/off, brightness, mode + static colors, style (response preset), the status pills in the header, problem banner |
| `src/screens/TestPattern.tsx` | Full-screen test patterns for the strip and its calibration, ◀ ▶ to switch ([Test pattern](#test-pattern)) |
| `src/screens/Layout.tsx` | Strip layout: start corner, direction, LEDs per side; preview and save ([Strip layout](#strip-layout)) |
| `src/screens/Outputs.tsx` | The two outputs, each with its own switch: ESP32 controllers (list, *Blink to identify*, *Search again*) and HyperHDR (host, port, priority, connection, the experimental *Full picture* switch); sends `set-outputs` |
| `src/screens/Setup.tsx` | First-run wizard *What lights do you have?*; `shouldShowSetup(status)` |
| `src/screens/hyperhdr.tsx` | The HyperHDR fields and connection line Outputs and the wizard share |
| `src/screens/Diagnostics.tsx` | Whether this TV supports capture, what its hardware reports, the live preview with *Test pattern*, the outputs' counters, settings warnings, the QR code of a pre-filled TV report ([Diagnostics](#diagnostics)) |
| `src/qr.ts` | QR code encoder (byte mode, level L) for the report link |
| `src/status.ts` | Status lines, problems (most important first) and the header pill from the service status |
| `src/controllers.ts` | The discovered controllers over HTTP: `/status` + `/config` once, `/metrics` every second while Home is shown; writes |
| `src/data/` | Adapters: `service.ts` (Tizen message port and AppControl glue around the `@ambilight/protocol` message helpers), `index.ts` (picks the backend; one `createEsp32Client` per controller, 3 s timeout), `mock.ts` (desktop browser, `?state=ok\|lost\|none\|off\|unsupported\|two`), `api.ts` (what the screens use) |

The launcher is drawn with the UI kit `@ambilight/ui` ([`packages/ui`](../packages/ui/README.md)),
the same as the controller's web app: tokens, icons, cards, switch, slider, mode options,
swatches, status pill and lines, problem banner, buttons, key hints and the live preview, at
the kit's TV density (`<html data-density="tv">`). The launcher passes the focus to them as
`focused` props; `src/style.css` keeps only the shell (rail, header, footer) and the screens'
grids.

Remote: ◀ ▶ ▲ ▼ move, OK activates. ◀ from the leftmost element, or Back in any section but Home,
moves the focus to the rail; there ▲ ▼ switch sections at once (the focus stays on the rail), OK or
▶ go into the section, Back goes to Home. Back on Home exits (it closes the test pattern, as does OK).

### Controls

Settings live on the controllers: the launcher talks to every ESP32 the service discovered
(`status.esp32.hosts`) over its HTTP API ([NETWORKING.md](NETWORKING.md#esp32-http-api)),
form-urlencoded with a 3 s timeout. A change goes to every controller that answers.

| Control | Request |
|---|---|
| Lighting off / on | `POST /save/power power=0\|1` to every controller. Capture keeps running for other outputs (HyperHDR) and for a strip switched back on from its web app |
| Brightness (◀ ▶ in 5% steps, after OK) | `POST /save/leds brightness=0..255`, sent 300 ms after the last key |
| Follow the picture / Static color | `POST /save/mode led_mode=1\|0` |
| Static color swatch | `POST /save/leds color=#rrggbb` (+ `led_mode=0`) |
| Style: *Movies* / *Everyday* / *Music* / *Games* | `POST /save/leds smoothing_ms=… saturation=…` from `responsePresets` (`@ambilight/protocol`) (+ `led_mode=1`). The tile matching every controller's config (`presetOf`) is marked; none while they differ or the values were set by hand (*Custom*). Firmware without `smoothing_ms` can't take a style |

### Test pattern

`src/screens/TestPattern.tsx`, opened from the live preview on Diagnostics: full-screen patterns to check the strip and
its calibration. ◀ ▶ switch (wrapping around), OK or Back close it; the last pattern is kept
until the app exits. A label in the middle of the screen (name, what the strip should do,
the keys) hides after 3 s and comes back on any key; it stays away from the edges where the
service samples. Only the current pattern is mounted: static ones are plain DOM, animated ones
CSS animations, except the color wheel, the only `requestAnimationFrame` loop, which runs only
while it is shown. The status poll pauses while the test pattern is open. Desktop preview:
`?screen=test&pattern=<id>`.

The regions are laid out around the sample points ([Capture pipeline](#capture-pipeline-capturecs)):
on the 1920×1080 stage, 8×8 px blocks 165 px in from the top and bottom and 125 px from the sides, at the middle of each quarter
(top, bottom) and third (left, right) of the edge. Edge bands are 174 px deep, so every point
sits inside its own side's band.

| `id` | Pattern | What to look for |
|---|---|---|
| `wheel` | Color wheel (animated): a rotating hue wheel on a 96×54 canvas, scaled up | The strip follows the colors at the edges |
| `red`, `green`, `blue`, `white`, `grey`, `black` | Solid colors (each its own pattern; grey is `#808080`) | The whole strip in that color; white and grey even and neutral; black: the strip goes dark |
| `sides` | Top red, right green, bottom yellow, left blue: the colors of the controller's calibration preview | Compare with the calibration preview: mapping and direction of each side |
| `quadrants` | Red top-left, green top-right, blue bottom-right, white bottom-left | Each corner its own color. The middle points of the left and right edges sit on the split and show a mix of the two |
| `chase` | A white 320 px block running clockwise along the edge from the top-left corner, one lap in 6 s (animated) | Order and direction of the strip |
| `ramp` | Grey steps from black to white along each edge, clockwise, one step per sample point (4 on top and bottom, 3 on the sides) | Gamma (even steps) and white balance (no tint) |
| `hue` | The whole screen cycling through the hue circle in 20 s (animated) | Color accuracy without spatial detail |
| `flicker` | 96 px patches of 1 px checkerboard around each sample point, with moving 1-on-2-off stripes or a scrolling line of text-like blocks (animated) | Aliasing of the 8 px sampling as flicker: compare smoothing settings |

### Picture

`src/screens/Picture.tsx`: the color correction and power settings of `POST /save/leds`, with
the ranges and defaults of `limits` from `@ambilight/protocol`. ▲ ▼ move between rows, ◀ ▶
change the focused value at once (brightness 5%, gamma and saturation 0.1, white balance 5,
limit 5 W, LED power 0.01 W; the two long ranges move ten steps at a time while the key
repeats). The screen shows the change right away and sends it 300 ms after the last key (also
when the screen is left), one `saveLeds` with every changed field, to every controller that
answers. With several controllers it shows the first one's values and *Mixed* where they
differ; a change then sets all of them.

| Part | What |
|---|---|
| Color | Brightness, gamma, saturation, white balance R / G / B |
| Power | Limit (`power_limit_w`, 0 = off), one LED at full white (`pixel_watts`), *Using now* from `/metrics` `power_w` with a meter against the limit (no limit: against full white at this brightness) and whether `power_limited` reduced the frame |
| Presets | *Natural* (the defaults), *Cinema* (gamma 2.4, saturation 1.2, white balance 255/236/214), *Vivid* (saturation 1.6); they set gamma, saturation and white balance only. *Save as preset* keeps the current ones as *My preset* in the TV's `localStorage` (this TV only) |
| Before and after | The current frame's edge colors (`capture.rgb`) and an approximation of what the controller makes of them: saturation in HSV, then white balance. Gamma is left out (it shapes the LEDs' response, not the screen's) |
| Reset to defaults | OK twice: brightness, gamma, saturation and white balance back to the defaults; the power settings stay (they describe the supply and the strip) |

No answering controller: an empty state with *Open Outputs*; ◀ there moves to the rail. A value
(slider or power tile) is edited only after OK: then ◀ ▶ change it, OK or Back end editing
(▲ ▼ end it and move on), and ◀ ▶ move between the elements again.

### Strip layout

`src/screens/Layout.tsx`, the same flow as the web app's *Layout* tab: a step indicator (Start
corner · Direction · LEDs per side · Check on the strip, following the focus), the
`StripLayoutDiagram` seen from the front (sides in the colors the calibration preview lights:
top red, right green, bottom yellow, left blue; LED 1 at the start corner; arrows for the
direction), a stepper per side (0–255, `limits.led_*`) with the total, *Light up the strip* and
*Save layout*.

Edits change a local draft. 400 ms after the last change (so a held key sends once) the draft
goes to `POST /preview/calibration` (10 s on the strip, not saved); *Light up the strip* sends
it at once. Only *Save layout* stores it (`POST /save/calibration`, which also sets `num_leds`
to the sum of the sides); the draft then follows `/config` again when `config_rev` changes.
Back with unsaved changes asks first (*Keep editing* / *Discard*, inline in the screen); leaving
through the rail keeps the draft for the next visit in this session.

Remote: on the diagram the arrows move between the corners and sides, OK on a corner starts
the strip there, OK on a side reverses the direction; ▶ from the right edge goes to the
steppers. There ▲ ▼ pick the side, ◀ ▶ remove / add one LED, and the number keys type a count
(digits within 1.5 s make one number; on the TV only once `tvinputdevice.registerKeyBatch`
succeeds, which needs the `tv.inputdevice` privilege, otherwise the hint is hidden). ◀ from
*Light up the strip* returns to the diagram.

The layout is stored on each controller, so the screen edits one: the first that answers.
With several, a picker above the diagram chooses which (switching with unsaved changes asks
first). No controller with its settings read: an empty state with *Open Outputs*.

### Outputs

`src/screens/Outputs.tsx`: where the colors go. Two cards side by side, each with its own
switch, both can be on at once. Every change is one `set-outputs` with both outputs
([Commands](#commands)): the settings in effect from `status.outputs` with the one change; the
service applies it live and saves it. On `ok: false` the card shows the service's `error` text
and nothing changed.

| Card | What |
|---|---|
| LED controllers (ESP32) | The switch sets `esp32.enabled`. The controllers in `status.esp32.hosts` with their state (as on Home), address, Wi-Fi signal (`/status` `rssi`) and firmware version; *Blink to identify* sends `POST /identify` to every answering controller, *Search again* the `rediscover` command. Off: the TV sends them nothing and Home reports no missing controller |
| HyperHDR | Host, port, priority as text inputs: OK focuses the real `<input>`, so the TV opens its on-screen keyboard; OK / Done keeps the value, Back / Cancel restores it, ▲ ▼ keep it and move on. Typed values are a draft (*not applied*) until *Apply and test* (or *Turn on and test* while off), which sends them with `enabled: true` and watches `status.hyperhdr` for 8 s: *Connected · answering* once replies arrive, otherwise the connection error. The switch turns it on with the fields as shown, or off keeping the address. Port and priority must be digits; ranges and the required host are checked by the service |

◀ ▶ move between the cards, ◀ from the ESP32 card goes to the rail. *Run setup again* opens the
[setup wizard](#setup-wizard) over the screen; Back closes it.

### Setup wizard

`src/screens/Setup.tsx`, full screen without the rail. Step 1, *What lights do you have?*:
*LED strip with an ESP32* (with the number of controllers found), *HyperHDR server* or *Both*;
◀ ▶ choose, OK continues, ▼ *Skip for now*. The strip alone sends `set-outputs` at once
(ESP32 on, HyperHDR off with its address kept) and closes. HyperHDR or Both go to step 2, host
and port: *Connect* sends `set-outputs` (HyperHDR on, ESP32 on only for Both), then shows the
connection like Outputs does and turns into *Done*. Back returns to step 1.

`shouldShowSetup(status)` is true while `status.outputs.source` is `package` (the outputs were
never set on this TV) and the wizard was not finished or skipped here (`localStorage`
`ambilight.setupDone`; without storage it shows again until the outputs are saved). In the
desktop preview `?screen=outputs&setup=1` opens it; the mock takes `?outputs=package|both|hyperhdr`.

### Status

Once per second while the page is visible (`visibilitychange` pauses it) the launcher sends
`{request: "status"}` to the service's local message port `ambilight.status` (Tizen
MessagePort — IPC between the two apps on the TV, not a network connection), with its own
port `ambilight.ui` as the reply port. The service answers `{status: "<JSON>"}`. Commands go
the same way: `{request: "command", command: "pause" | "resume" | "rediscover" | "set-outputs"
| "set-capture", id?}` → `{result: "{ok, error}", id?}` ([Commands](#commands)).

| Section | Fields | Shown as |
|---|---|---|
| `version` | Package version (`tizen-manifest.xml` / `config.xml`, synced from `package.json`), read at run time with `app_get_version`; `null` if it can't be read | — |
| `capture` | `state` (`waiting` / `starting` / `running` / `paused` / `failed`), `failure` (`library` / `symbols` / `hardware`; `null` with `failed` = unexpected exception), `error`, `failedAttempts`, `retryInMs`, `hw` (HwCondition), `frames`, `frameMs`, `lastFrameAgoMs`, `reads`, `badReads`, `lastBadRet`, `h`, `v`, `rgb` (hex, `EdgeFrame` order) | *Screen capture* line, problem banner, live preview |
| `captureSettings` | `delayMs` in effect, `source` (`default` / `model` = this model's default from `Config.ModelCaptureDelays` / `saved` = set with `set-capture`), `defaultDelayMs` (this TV's default), `model` (system info `model_name`, `null` if unknown). Missing from services older than 1.4.0 (one can still run right after an update) | [Diagnostics](#diagnostics) *Capture timing* |
| `esp32` | `enabled`, `hosts` (discovered; also `tools/server.py`), `framesSent`, `sendErrors`, `lastError` | One line per controller. *Streaming* when its `/metrics` `last_frame_ms` < 2 s; without it, *Sending* when `framesSent` grows (handed to the network, not confirmed) |
| `hyperhdr` | `enabled`, `endpoint`, `connected`, `replies`, `lastError` | *HyperHDR* line |
| `outputs` | The output settings in effect, as `set-outputs` takes them: `esp32.enabled`, `hyperhdr.enabled` / `host` / `port` / `priority`, and `source` (`package` = `res/ambilight.json`, `saved` = set with `set-outputs`). An invalid HyperHDR section of `res/ambilight.json` shows as `enabled: false` | [Outputs](#outputs-1) switches and fields; `source: "package"` shows the [setup wizard](#setup-wizard) |
| `configWarnings` | Problems in `res/ambilight.json`, or saved outputs or capture settings that couldn't be used | Problem banner |

`library` / `symbols` failures mean the TV doesn't expose the capture API; `hardware`
means `get_rgb_measure_condition` reported an unusable state (retried). A `running` capture
whose reads all fail, or with no frame for 2 s, is shown as not working. `paused` keeps the
last frame's fields; `retryInMs` is left out, since nothing is retried while paused. No
message port means the service isn't running (*Start* launches it with AppControl
`command=start`); no reply for 3 s means it doesn't respond. No controller in `hosts`, or
one that stops answering HTTP, shows *Search now* (`rediscover`).

### Diagnostics

The *Diagnostics* section shows the same status in full, for a TV compatibility report:

| Section | Content |
|---|---|
| This TV | Verdict (same reading as Home's banner: *This TV is supported*, *does not expose the capture API* for a `library` / `symbols` failure, *hardware is not ready* for `hardware`, stalled / failing reads), model (`tizen.systeminfo` `model_name`), app and service versions, the capture library and whether it loaded, `hw` (`ret`, screen, slots, block size, delay in use and the one the hardware asks for), frame time and fps, failed reads per frame with `lastBadRet`; while `failed`, the attempts, the retry time and `error` |
| Capture timing | `captureSettings`: OK, then ◀ ▶ step the delay through 20–100 ms (and this TV's default), with the frame rate it gives (`delay × ceil(reads / slots)`); sent as `set-capture` 400 ms after the last press. Landing on the default sends `delayMs: null`, so the TV follows its default again. Without `captureSettings` (an older service still running) it says to restart the TV |
| Output settings | `outputs.source` and `configWarnings` |
| Live preview | `capture.rgb` as inner bands and what the first controller's LEDs show as dots, the fps; OK opens the *Test pattern* (closing it comes back here) |
| Outputs | Per controller: its status line (as on Home), firmware and Wi-Fi from `/status`, uptime, heap (free, lowest, total), `frames_rx` and the last frame's age from `/metrics`; the service's `framesSent` / `sendErrors` / `lastError`; HyperHDR: connection, `replies`, `lastError` |
| Report this TV | QR code of `issues/new?template=tv-compatibility.yml` with `title`, `model`, `result` (*Works* / *Partially works* / *Doesn't work* from the verdict; left out while the status can't tell) and `log` filled in: the `HwCondition` line in the service's event format, the capture state with `frameMs` / `reads` / `badReads` / `lastBadRet`, or the `CaptureError` with `failure` and `error`, and a `Source` line per capture (`state`, `chosen`, `failure`, no picture) |

The report is rebuilt only when the verdict, the hardware reply or the versions change, so the
QR code holds still while a phone reads it (frame counts and retry times stay out of it).
`src/qr.ts` encodes it (byte mode, level L, smallest version; about 1.6 kB gzipped); a typical
report is version 13 (69×69 modules).

There is no event log on this screen: the service keeps none, it only POSTs its events to
`tools/server.py` ([Event log](#event-log)).

Remote: ▲ ▼ move between the sections (left column, then right) and scroll a section that
is taller than the screen; ◀ goes to the rail. On *Capture timing* OK starts changing the
delay (◀ ▶); OK or Back ends, ▲ ▼ end and move on.

### Commands

The same port takes commands (`ServiceCommands.cs`): `{request: "command", command: "<name>",
id?}`, answered to the reply port with `{result: "<JSON>", id?}`, where the JSON is
`{"ok": true|false, "error": null|"<why>"}`.

| `command` | Effect |
|---|---|
| `pause` | Stops capture and keeps it stopped — no retries — until `resume` (or AppControl `command=start`, or a restart of the service). Outputs stay connected; `capture.state` becomes `paused` |
| `resume` | Re-initialises capture right away, like AppControl `command=start` does for capture (also skips a pending retry delay) |
| `rediscover` | Probes for ESP32s / `tools/server.py` now instead of at the next scheduled attempt |
| `set-outputs` | Takes `outputs`: a JSON string `{"esp32": {"enabled"}, "hyperhdr": {"enabled", "host", "port", "priority"?}}` ([schema](../protocol/schemas/service/outputs.schema.json)). Saves it, then starts / stops the outputs to match — no restart ([Outputs](#outputs)). Same ranges and defaults as `res/ambilight.json` (port 1–65535, priority 50–250, default 150; a host is required while HyperHDR is enabled), but strict: an unknown key, a missing one (only `priority` may be left out) or any invalid value rejects the whole command and changes nothing. The HyperHDR image size isn't part of it and stays as it was |
| `set-capture` | Takes `capture`: a JSON string `{"delayMs": 20–100 \| null}` ([schema](../protocol/schemas/service/capture.schema.json)); `null` = this TV's default. Saves it, then the running capture uses it from its next frame (a pause stays a pause). Strict like `set-outputs` |

A missing, unknown (names are case-sensitive) or failing command answers `ok: false` with the
reason in `error`. A pause is not saved: the service starts capturing again when it restarts
(e.g. with the TV).

**Request id.** A command may carry `id` (a string of up to 64 characters); the reply then
carries the same `id` next to `result`. Replies are otherwise matched to requests by order, so
a reply that arrives after the launcher gave up on it (3 s) would be taken for the answer to
the next command; with ids the launcher can tell. A request without `id` (older launchers)
gets a reply without one. A longer id is not run and answered `ok: false` without an `id`.

**Saved outputs.** `set-outputs` writes `outputs.json` to the app's data directory (Tizen
`DirectoryInfo.Data`) before applying it, so `ok: true` means applied *and* kept. The file is
written to a temp file, flushed to the disk and renamed over the old one, so a power cut
leaves either the old or the new settings, never half a file. It holds only what
`set-outputs` sets — `esp32.enabled` and `hyperhdr.enabled` / `host` / `port` / `priority`.
From the next start on it is merged over `res/ambilight.json`: those keys come from the
saved file, everything else (the HyperHDR image size) from the package, so a newer package's
values apply even after `set-outputs`; the status says `outputs.source: "saved"`. Problems
of `res/ambilight.json` with the image size are still reported in `configWarnings`. Saved
files from older versions also carry `hyperhdr.imageWidth` / `imageHeight`; those keys are
ignored. A saved file that can't be read or isn't valid is ignored: the service falls back to
`res/ambilight.json` and reports it as the first `configWarnings` entry / `ConfigWarning`
event. The file goes away with the app's data (reinstalling after an uninstall, or clearing
the app's data).

**Saved capture settings.** `set-capture` writes `capture.json` (`{"delayMs": n | null}`) to
the same directory, the same way. At start the service reads the TV model (system info
`model_name`) for its default and takes the saved delay over it; a saved file that can't be
used is ignored with a `configWarnings` entry, and the default applies.

---

## 3. ESP32 firmware (`esp32/src/`)

Arduino/PlatformIO project. All subsystems are singletons initialized in `setup()` and
driven in `loop()`.

### Boot sequence (`main.cpp`)

```
1. Config::begin()              load settings from NVS
2. NetworkManager               connect STA (12 s timeout); fall back to AP "ambilight-setup"
3. OTAManager::begin()          Arduino OTA
4. RemoteLogger::begin()        Telnet log server on port 2323
5. LEDController::begin()       FastLED init, then repaint(): static color in plain mode,
                                dark in dynamic mode (until frames arrive) or with the lighting off
6. WebPortal::begin()           HTTP config UI on port 80
7. UDPReceiver::begin()         listen on UDP 9001 for frames
8. DiscoveryResponder::begin()  answer discovery probes on UDP 9003
```

**Factory reset**: hold BOOT (GPIO 0) for 3 s at any time → wipes NVS → restarts.

### Networking (`NetworkManager`)

- **STA mode**: connects via DHCP, then switches to a static IP with the last octet
  `preferredLastOctet` (setting, default 245) in the gateway's subnet, reusing the gateway
  and mask. This makes the address predictable without a DHCP reservation. If that address
  can't work on the network (outside the subnet, the router's own address, network or
  broadcast address — `StaticIp.h`), the DHCP address is kept and the reason logged.
  Nothing checks whether another device already uses it. `0` keeps the DHCP address.
  `handle()` supervises the link, since `WiFi.setAutoReconnect()` stops retrying on its own:
  when it drops, the saved network is re-begun at once and then every 60 s, and after 90 s
  down the board restarts (`reset_reason` `sw` in `/metrics`). Only a link that was up
  counts, so a board that never joined doesn't restart in a loop.
- **AP mode**: opens the open network `ambilight-setup` and a captive-portal DNS that
  resolves every name to 192.168.4.1. If Wi-Fi credentials are saved (the AP is only a
  fallback, e.g. the router was still booting), it runs in `WIFI_AP_STA` mode and retries
  the station connection for 15 s every 60 s while no client is connected to the AP;
  once connected it restarts into plain STA mode.

### LED control (`LEDController`)

| Mode | `ledMode` | Behavior |
|------|-----------|----------|
| Plain | 0 | All LEDs show `colorR/G/B`; UDP frames are ignored |
| Dynamic | 1 | UDP frames drive the strip; fades to black 5 s after the last frame |

**Power gating**: with the `power` setting off the strip is dark in both modes and UDP
frames are ignored; brightness, color and mode are kept and come back when it is turned
on. What owns the strip is decided in `LightOutput.h` (host-tested), highest priority
first: identify blink → calibration preview → dark (power off) → plain / dynamic. Boot,
every change of power or mode, and the end of a preview or identify go through
`repaint()`, which draws the current owner: the static color in plain mode, black
otherwise (dynamic frames then blend back in). While frames aren't applied (power off,
plain mode, preview) `repaint()` also drops the last decoded frame, so turning the lighting
or dynamic mode back on stays dark until a fresh frame arrives instead of fading in an old
one.

Frame processing (`applyAmbilight()`, the steps in `ColorPipeline.h`, host-tested in
`test/test_color_pipeline`). Colors stay RGB throughout: dark or grey samples have a noisy,
undefined hue, so going through HSV invented colors between neighbouring samples.

1. **Ring smooth**: a 1-2-1 blur of the samples around the screen.
2. **Saturate** around the Rec.709 luma (`saturation`), so the brightness stays the same.
3. **Interpolate** each side's samples to its LED count (`ledTop/Right/Bottom/Left`) in RGB,
   then **map** the sides onto the physical strip using `startCorner` and `clockwise`.
4. **Pick the path** per LED from how its target changed since the last frame (not from
   what it shows, so a fade that the LED lags behind stays smooth):
   - small change, including every step of a fade: `smoothing_ms` (default 200, 0 = none);
   - a scene cut (the frame's average luma moves by more than 20 %) or a large step down:
     40 ms, so cuts stay crisp;
   - a large step up (luma by more than 20 %, or a channel by more than 96: a color cut at the
     same brightness) without a scene cut: half of `smoothing_ms`, at least 40 ms. A flash or
     a subtitle on one sample is followed but softened instead of strobing;
   - the first frame after the strip was dark or cleared, and going dark 5 s after the last
     frame: 500 ms, a fade instead of a pop.
5. **Dark threshold** on the output luma with hysteresis (off below 2, on again above 4), so
   near-black scenes don't toggle LEDs.

`update()` runs at ~60 Hz and moves each LED toward its target with that path's time constant
(8.8 fixed point, independent of the update rate), then applies the output lookup table
(white balance, then gamma).

`showCalibrationPreview()` lights the sides red / green / yellow / blue
(top / right / bottom / left) and the first LED white for 10 s. When it expires,
`update()` clears it and `repaint()`s the current output.

**Identify** (`POST /identify`, `startIdentify()`): blinks white
`ESP32_IDENTIFY_BLINKS` (3) times over exactly `ESP32_IDENTIFY_DURATION_MS` (2 s), split
into equal on / off slots of ≈ 333 ms and ending on an off slot (timeline in
`LightOutput::Identify`), driven from `update()` without blocking, at the configured
brightness and power limit. It covers every LED that may be lit — the driven count, LEDs
a longer calibration preview left lit and the calibrated layout (`Identify::coverage()`)
— and clears them all when it ends, in the same `FastLED.show()` as the `repaint()` that
restores the output (one show, no black frame in between). It works with the lighting off.
While it runs, other redraws (`setNumLeds()`, `repaint()` after a mode, power or color
change, brightness and power-limit updates, a new preview) only update state
(`LightOutput::redrawsNow()`): the blink re-applies its current phase on the next update,
and the end of the blink shows the new state. Frames keep updating the dynamic target
during the blink. Not saved.

`UDPReceiver` drains all queued datagrams each loop and applies only the newest frame.
It counts every valid datagram (`frames_rx`, `last_frame_ms` in `GET /metrics`), applied
or not.

Limits: `MAX_LEDS = 1500`, up to 255 LEDs per side, data on GPIO 23, color order BRG
(see [HARDWARE.md](HARDWARE.md#led-color-order)).

### Web portal (`WebPortal`)

The phone web app in `esp32/web/` (Preact + TypeScript; `preact`, `@ambilight/protocol` and
`@ambilight/ui` are its only runtime dependencies) is built by `scripts/embed_web.py` (a
PlatformIO pre-build step running `npm run build`) into a single HTML file, gzipped (≈ 23 KB),
embedded as `src/web_ui.h` and served from flash with `Content-Encoding: gzip` — no
SPIFFS/LittleFS, no webfonts or external requests (the captive portal is offline). It talks
to the API through `@ambilight/protocol` (`createEsp32Client`, generated types, slider ranges
and defaults from `limits`; see [protocol/README.md](../protocol/README.md#using-ambilightprotocol))
and looks like the TV launcher: the same tokens and components from the UI kit
[`packages/ui`](../packages/ui/README.md), at phone density.

**First-time setup comes first:** while `GET /status` reports `mode: "AP"` (captive portal
on `ambilight-setup`) the app opens a Wi-Fi setup screen instead of the tabs: network name
and password → `POST /save/network` (an empty `wifi_ssid` / `ota_host` is never sent), then
what happens next: the controller restarts and joins the network, it is found at
`http://<ota_host>.local` or `<subnet>.<ip_octet>`, and the TV finds it by itself. *Skip*
opens the tabs anyway.

Otherwise a bottom tab bar with four tabs (the URL hash keeps the tab: `#home`, `#picture`,
`#layout`, `#device`):

| Tab | What | Requests |
|---|---|---|
| Home | Problem banner (no frames for 30 s while following the picture, power limit dimming, controller not answering); *Lighting* switch; *Brightness*; *Mode*: Follow the picture / Static color with the TV's six swatches and a custom color; live status: receiving from the TV (`last_frame_ms` < 2 s) with frames and age, estimated strip power, Wi-Fi signal, whether the schedule keeps the strip dark; *Allowed hours*: on/off, from, to, time zone (the browser's is suggested) | `POST /save/power`, `/save/schedule`, `/save/leds` (brightness, color; 300 ms after the last change), `/save/mode`; `GET /metrics` every 2 s while the page is visible, `GET /status` every 10 s |
| Picture | Gamma, saturation, white balance R/G/B, *Reset color to defaults*; power limit and one LED's power, power used now | `POST /save/leds` |
| Layout | Strip diagram (corners: start, sides: direction, colored as the preview lights them), LEDs per side, *Light up the strip*, *Save layout* | `POST /preview/calibration` 400 ms after each change, `POST /save/calibration` on save |
| Device | Firmware, uptime, memory, Wi-Fi; *Blink to identify*; *Restart* (after a confirmation); Wi-Fi, fixed address, OTA name and password, the strip's data pin | `POST /identify`, `/restart`, `/save/network` |

Settings are saved to NVS on change; `Config::sanitize()` clamps them to
valid ranges on every load and save. Every `Config::save()` (one per successful save
request; rejected requests return before it) bumps the settings revision, `config_rev` in
`GET /metrics`, which starts at a random value at boot, so clients polling the metrics
notice changes made by another client (see
[NETWORKING.md](NETWORKING.md#esp32-http-api)). Only network changes and `POST /restart`
restart the device. Every response carries `Access-Control-Allow-Origin: *` and `OPTIONS` on any
path answers the CORS preflight (see [NETWORKING.md](NETWORKING.md#esp32-http-api)).

The firmware uses the `min_spiffs.csv` partition table: two 1.875 MB OTA app slots.

### Other

- **Allowed hours** (`Schedule`, window and time zone check in the host-tested
  `ScheduleWindow.h`): off by default. The time comes from `pool.ntp.org` /
  `time.google.com` over SNTP, asked for only while the schedule is on. Checked once a second;
  while the time isn't known (no internet access) the strip works as usual. After a restart
  the strip follows the picture for the moment until the first answer. `GET /metrics` says
  whether the schedule keeps the strip dark (`schedule_dark`).
- **OTA** (`OTAManager`): standard Arduino OTA; hostname and password from settings
  (default password `123456`).
- **Remote logger** (`RemoteLogger`): mirrors all log output to Serial and to one Telnet
  client on port 2323, sending whole lines.

---

## 4. Configuration reference

### TV service (`tv/service/Config.cs`) — compile-time constants

| Constant | Default | Description |
|---|---|---|
| `HttpPort` | 9000 | Event log target port |
| `UdpPort` | 9001 | Color frame target port |
| `DiscoveryPort` | 9003 | Discovery broadcast port |
| `DiscoveryTimeoutMs` | 2000 | How long to collect replies per attempt |
| `DiscoveryMaxRetries` | 30 | Quick attempts before slowing down |
| `DiscoveryRetryDelayMs` | 10000 | Interval between attempts after that (discovery never gives up) |
| `DiscoveryRefreshMs` | 30000 | Re-probe interval once hosts are known |
| `OutputConfigFile` | `ambilight.json` | Output settings file in the package's `res/` folder |
| `SavedOutputsFile` | `outputs.json` | Output settings saved by `set-outputs`, in the app's data directory; merged over `OutputConfigFile` (wins for the keys `set-outputs` sets) |
| `TargetCaptureW` | 4 | Sample points per horizontal edge |
| `TargetCaptureH` | 3 | Sample points per vertical edge |
| `EdgeInsetTopBottomPx` | 330 | Distance of the top and bottom sample points from the edge, in HW pixels (3840 × 2160 on 4K): below the ~277 px black bars of 2.39:1 films |
| `EdgeInsetSidePx` | 250 | Distance of the left and right sample points from the edge |
| `CaptureDelayMs` | 20 | Default delay between `set_position` and `get_pixel` |
| `ModelCaptureDelays` | S90C: 35 | Longer defaults by a regex on the model code (the first match wins). S90C: at 20 ms single points jump on a still picture (#33) |
| `SavedCaptureFile` | `capture.json` | Capture delay saved by `set-capture`, in the app's data directory; replaces this TV's default |

### TV output settings (`tv/service/res/ambilight.json`)

JSON (comments allowed), bundled into the package. `esp32.enabled` (default `true`) and the
`hyperhdr` section (host, port, priority, image size; disabled by default). Keys, defaults and
validation: [HYPERHDR.md](HYPERHDR.md#setup). Invalid sections are disabled and reported as
`ConfigWarning` events. These are the settings until the launcher saves its own with the
[`set-outputs`](#commands) command, which then replace them — see *Saved outputs* there.

### ESP32 settings (NVS)

Stored in the `ambilight` NVS namespace, editable in the web UI (`esp32/src/Config.h`):

| Field | API name | Default | Description |
|---|---|---|---|
| `wifiSSID` / `wifiPassword` | `wifi_ssid` / `wifi_pass` | empty | Station credentials |
| `otaHostname` / `otaPassword` | `ota_host` / `ota_pass` | `ambilight` / `123456` | OTA settings |
| `numLeds` | `num_leds` | 300 | LEDs driven (set to the sum of the sides on calibration save) |
| `brightness` | `brightness` | 100 | 0–255 |
| `colorR/G/B` | `color` | white | Color in plain mode |
| `ledTop/Right/Bottom/Left` | `led_top` … | 10 / 6 / 10 / 6 | LEDs per side |
| `startCorner` | `start_corner` | 0 | 0 = top-left, 1 = top-right, 2 = bottom-right, 3 = bottom-left |
| `clockwise` | `clockwise` | true | Strip direction from the start corner |
| `ledMode` | `led_mode` | 1 | 0 = plain, 1 = dynamic |
| `power` | `power` | true | Lighting on/off (`POST /save/power`, `0`/`1`). Off: dark in both modes, UDP frames ignored; other settings kept |
| `gamma` | `gamma` | 2.2 | Gamma correction (UI range 0.5–3.0) |
| `saturation` | `saturation` | 1.0 | Saturation multiplier (UI range 0–2) |
| `smoothingMs` | `smoothing_ms` | 200 | Time constant of the smoothing of small changes in ms (0–1000, 0 = none); scene cuts and large steps down use 40 ms, large steps up half of it (at least 40 ms) |
| `whiteBalanceR/G/B` | `wb_r` / `wb_g` / `wb_b` | 255 | Per-channel scale |
| `preferredLastOctet` | `ip_octet` | 245 | Static IP last octet in the router's subnet; 0 = DHCP; valid 0–254 (checked against the real gateway/mask at connect) |
| `powerLimitW` | `power_limit_w` | 0 | Max estimated strip power in W; 0 = no limit (0–2000) |
| `pixelWatts` | `pixel_watts` | 0.72 | Power of one LED pixel at full white, W (0.05–5) |
| `dataPin` | `data_pin` | 23 | GPIO of the strip data line (output pins only: 2, 4, 5, 13–19, 21–23, 25–27, 32, 33). Saved with `POST /save/network`, applied after the restart |
| `schedule` | `schedule` | false | Allowed hours on (`POST /save/schedule`): outside `schedule_from`–`schedule_to` the strip is dark as with the lighting off, inside them nothing is switched on by itself. Needs `time_zone` |
| `scheduleFrom` / `scheduleTo` | `schedule_from` / `schedule_to` | 1020 / 1380 | Start and end (not included) of the allowed hours, minutes since local midnight (0–1439). `to` before `from` runs past midnight, equal is the whole day |
| `timeZone` | `time_zone` | empty | POSIX TZ string with the daylight saving rule, e.g. `CET-1CEST,M3.5.0,M10.5.0/3`; empty = not set |
