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
│  WledFinder.cs — finds WLED on the subnet                          │
│  StatusPort.cs — answers the launcher's status requests, commands  │
│  tv/ui — launcher web app (built from tv/app: controls, status)    │
└──────────────────┬───────────────────────────────────┬─────────────┘
                   │ UDP 4048 (same LAN)               │ TCP 19400 (optional)
                   ▼                                   ▼
                                       HyperHDR server — see HYPERHDR.md
┌─────────────────────────────────────────────────────────────┐
│  WLED controller (stock WLED firmware) ──►  LED strip       │
│  DDP on UDP 4048 for colors, JSON API for on/off            │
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
3. Starts the enabled outputs and, after 2 s, the capture loop (`Capture.Run()`, run and
   restarted by `CaptureLoop.cs` on its own thread). Capture does **not** wait for
   discovery — frames go to whichever outputs have somewhere to send.
4. If capture fails (library or symbols missing, invalid HW condition), retries after
   1, 2, 3, 5 and 10 s (the video processor is often not ready right after the TV boots), then
   every 30 s.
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
| `HyperHdrOutput` | TCP to HyperHDR's FlatBuffers server | own sender + reader threads, one-frame mailbox | Renders a small image (`EdgeImage.cs`); reply-based liveness, reconnect backoff 1–5 s. See [HYPERHDR.md](HYPERHDR.md) |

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
`assets/app.css`) for Chromium M85, the web engine of Tizen 6.5 (2022 TVs), the oldest
supported. `preact` is the only runtime dependency besides two packages linked with `file:`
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
| `src/screens/Outputs.tsx` | The two outputs, each with its own switch: ESP32 controllers (list, *Blink to identify*, *Search again*) and HyperHDR (host, port, priority, connection); sends `set-outputs` |
| `src/screens/Setup.tsx` | First-run wizard *What lights do you have?*; `shouldShowSetup(status)` |
| `src/screens/hyperhdr.tsx` | The HyperHDR fields and connection line Outputs and the wizard share |
| `src/screens/Diagnostics.tsx` | Whether this TV supports capture, what its hardware reports, the live preview with *Test pattern*, the outputs' counters, settings warnings ([Diagnostics](#diagnostics)) |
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
(top, bottom) and third (left, right) of the edge. Edge bands are 160 px deep, so every point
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
*LED strip with WLED* (with the number of WLED controllers found), *HyperHDR server* or *Both*;
◀ ▶ choose, OK continues, ▼ *Skip for now*. The strip (and Both) go to *Which WLED drives the
strip?*: the controllers in `status.esp32.found` (name, address, WLED version, LED count). OK on
one saves its address as `wled_host`; *Find it automatically* saves an empty one; *Search again*
sends `rediscover`. The strip alone then sends `set-outputs` (strip on, HyperHDR off with its
address kept) and closes. HyperHDR (and Both, after the WLED step) ask for host and port:
*Connect* sends `set-outputs` (HyperHDR on, the strip on only for Both), then shows the
connection like Outputs does and turns into *Done*. Back returns to the previous step.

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

## 3. LED controller

The strip is driven by a stock [WLED](https://kno.wled.ge/) controller. Layout, brightness,
color correction and smoothing run in the TV service (`LedPipeline.cs`, `WledOutput.cs`); WLED
only shows the colors it receives. See [WLED.md](WLED.md).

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

### LED settings (`tv/service/LightSettings.cs`)

Saved on the TV by the service, in the JSON names of
[`protocol/schemas/esp32/settings.schema.json`](../protocol/schemas/esp32/settings.schema.json),
which also holds their ranges and defaults. `wled_first_segment` (default `false`) makes the TV
turn only segment 0 on and off instead of the whole controller.
