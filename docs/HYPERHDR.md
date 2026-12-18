# HyperHDR output

The TV service can stream to a [HyperHDR](https://github.com/awawa-dev/HyperHDR) server instead of — or in addition to — this project's ESP32 firmware. HyperHDR then drives whatever LEDs it is set up for (WLED, Hyperk, Adalight, Philips Hue…), with its own smoothing and color calibration.

Tested on a Samsung S95B (2022) with HyperHDR in [#14](https://github.com/exzos28/tizen-os-ambilight/issues/14), and in CI against a real HyperHDR v22 server (streaming, registration, the server freezing, crashing and restarting).

## How it works

```
TV service ── 14 edge samples ──► 64×36 image ──► HyperHDR FlatBuffers server (TCP 19400)
                                                     │
                                                     └─► your LED device(s)
```

The TV measures 14 points along the screen edges (~7 updates/s). For HyperHDR the service turns them into a small image: every pixel takes the color of the nearest screen edge, interpolated along that edge — the same interpolation the ESP32 firmware uses. HyperHDR treats it like any other video source and maps it to LEDs with its own LED layout.

## Full picture (experimental)

With **Full picture** on (Outputs in the TV app, or `hyperhdr.fullFrame`), HyperHDR gets the video itself, downsampled to 160×90, instead of the image made from 14 samples, so every LED follows its own part of the picture ([#74](https://github.com/exzos28/tizen-os-ambilight/issues/74)).

- **Where it comes from**: the TV's software video capture (the video plane, [ARCHITECTURE.md](ARCHITECTURE.md#video-plane-capture)), from the same capture call as the edge samples. It needs the capture to work on the TV: usually a Partner certificate.
- **When**: while the video plane has a picture. Menus, the TV app itself and protected video (Netflix, HDMI with HDCP) have none: HyperHDR gets the edges then, also at 160×90, so its image size doesn't change. Pictures come back after 0.5 s without a gap. If the picture stays black for a second while the hardware capture sees one (protected video on some firmware), the edges are used too.
- **What it costs**: the video plane then runs all the time HyperHDR is connected, next to the hardware capture, and every frame is downsampled (~5 ms): on a QN92D with a video playing the service uses 28–36 % of one CPU core (of four) instead of ~7 %, most of it the TV's own capture call. Off while HyperHDR isn't connected. The `Resources` log line lists the busiest threads.
- **ESP32 controllers** keep getting the 14 samples.
- **TVs with only the screen capture** (e.g. an AU9000, [ARCHITECTURE.md](ARCHITECTURE.md#screen-capture)): its pictures (320×180, menus included) are used the same way; it isn't started for the full frame alone.
- **`captureBackend: "ppi"`** runs no software capture: HyperHDR gets the edges (a `ConfigWarning` says so).
- **Colors**: the video plane holds the picture before the TV's own processing. On 2025 TVs it can be HDR (PQ), which looks washed out; HyperHDR's HDR tone mapping for Flatbuffers is one switch for every source, so it doesn't help here. Keep HyperHDR's black-border detection off.
- **Status**: Outputs and the status's `hyperhdr.image` say whether HyperHDR gets the picture or the edges, and `edgesWhy` why the edges.

## Setup

**1. HyperHDR (v20 or newer)**

- *Network services* → *Flatbuffers server*: enabled (default), port `19400` (default).
- *LED layout*: set it up for your strip as for any video source.
- *Black border detection*: **off**. With only 14 samples, a dark top or bottom edge can look like a letterbox bar and get cropped.
- *Flatbuffers server* → *HDR tone mapping*: off (the TV already delivers SDR-range colors).
- *Smoothing*: consider raising the time from the default to ~250 ms. Frames arrive every ~140 ms, so a longer smoothing window hides the steps.
- If the TV is in a different subnet than HyperHDR, allow its address in HyperHDR's network settings — otherwise HyperHDR closes the connection right after it opens (the service log then says so).

**2. On the TV: the launcher's Outputs screen**

Open the Ambilight app on the TV, then *Outputs* in the menu (on the first start the setup
wizard asks *What lights do you have?*: pick *HyperHDR server* or *Both*). In the *HyperHDR*
card enter the host (OK opens the TV keyboard), the port (`19400`) and, if needed, the
priority, then *Apply and test*: the card shows *Connected · answering* once HyperHDR replies,
or the connection error. The switch turns the output on and off; the ESP32 card has its own
switch, so both can run at once. Changes apply at once — no rebuild or reinstall — and are
saved on the TV, where they take precedence over those keys of `res/ambilight.json` (the
image size still comes from the file) ([ARCHITECTURE.md § Outputs](ARCHITECTURE.md#outputs-1)).

**Or: the package defaults**

`tv/service/res/ambilight.json` holds the outputs a fresh install starts with (bundled into
the package, so changing it means rebuilding and reinstalling — see
[INSTALL.md § TV apps](INSTALL.md#4-tv-apps)):

```jsonc
{
  "esp32":    { "enabled": true },          // set to false if you have no ESP32 from this project
  "hyperhdr": {
    "enabled": true,
    "host": "192.168.1.50",                 // IP of the HyperHDR machine
    "port": 19400,
    "priority": 150,                        // 50–250, lower wins
    "imageWidth": 64,
    "imageHeight": 36
  }
}
```

| Key | Default | Notes |
|-----|---------|-------|
| `esp32.enabled` | `true` | Stream to ESP32 controllers found by discovery |
| `hyperhdr.enabled` | `false` | |
| `hyperhdr.host` | — | Required when enabled. An IP address is safest; a host name must be resolvable by the TV. A `,` or `،` that the TV keyboard types for the dot is read as `.` |
| `hyperhdr.port` | `19400` | HyperHDR's Flatbuffers server port |
| `hyperhdr.priority` | `150` | HyperHDR shows the source with the **lowest** number. Its own USB/system grabbers use 240/245, so 150 overrides them while the TV is streaming |
| `hyperhdr.imageWidth` / `imageHeight` | `64` / `36` | 8–256. Larger doesn't add detail (there are only 14 samples), only makes each LED area smoother |
| `hyperhdr.fullFrame` | `false` | Send the video's full frame when there is one ([Full picture](#full-picture-experimental)) |

An invalid section is disabled and reported as a `ConfigWarning` event in the service log (see [tools/server.py](../tools/README.md)). Settings sent with `set-outputs` use the same keys, ranges and defaults (without the image size, which always comes from `res/ambilight.json`), but an invalid value there rejects the whole change instead.

## Behaviour

- **Connection**: connects with a 3 s timeout, registers as `Tizen Ambilight` with the configured priority, then sends one image per captured frame.
- **Dead server detection**: HyperHDR answers every message. If no answer arrives within 3 s (e.g. the HyperHDR machine lost power), the connection is dropped and re-established.
- **Reconnect**: after 1 s, then 2 s, 4 s and every 5 s while the server stays down. Launching the service again (AppControl `command=start`, the launcher's *Start* while the service is not running) reconnects immediately.
- **Releasing the LEDs**: when the TV service stops or the connection drops, HyperHDR removes the source and falls back to its next one.
- **ESP32 in parallel**: with `esp32.enabled` the ESP32 output keeps working at the same time; neither output can slow the other down.
- **Diagnostics**: `HyperHdrConnected`, `HyperHdrDisconnected` (with the reason; repeated failures are logged about once a minute) and `HyperHdrReplyError` events go to the service log. Events from before a log host was found (including `ConfigWarning`) are queued and delivered once `tools/server.py` is discovered.

## Limitations

- **TV standby**: what capture returns while the TV is in standby has not been measured. If the service keeps sending black frames, the TV source keeps its priority in HyperHDR until the service stops.
- **Same samples for every output**: the number of sample points is shared by all outputs; raising it for HyperHDR also lowers the ESP32 frame rate. The [full picture](#full-picture-experimental) gives HyperHDR more where the video capture works.

## Third-party code

The TV service uses [Google.FlatBuffers](https://www.nuget.org/packages/Google.FlatBuffers) (Apache-2.0) to encode messages; it is bundled into the TV package. The message layout follows HyperHDR's `hyperhdr_request.fbs` (MIT).
