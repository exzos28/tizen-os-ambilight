# TV apps

| Path | What |
|------|------|
| `service/` | .NET Tizen service that captures screen edge colors and streams them to ESP32 controllers (UDP) and, optionally, a HyperHDR server (TCP) |
| `app/` | Source of the launcher (Preact + TypeScript + Vite, drawn with the UI kit [`@ambilight/ui`](../packages/ui/README.md) like the controller's web app): lighting on/off, brightness, mode, style, whether the TV supports capture and where the colors go |
| `ui/` | The launcher as packaged: `config.xml`, `icon.png` (512 × 512, rendered from `icon.svg` with `scripts/render_icons.sh`, which also renders the service's `Service.png`), `tizen_web_project.yaml`, plus `index.html` and `assets/` built by `app/` (not in git) |

Both apps ship as one hybrid package — building `ui/` also builds `service/`. Build the launcher first, then build `ui/` in VS Code as before:

```sh
cd tv/app && npm ci && npm run build   # writes ui/index.html and ui/assets/
```

`npm run dev` in `app/` runs the launcher in a desktop browser against a built-in mock (`?state=ok|lost|none|off|unsupported`). Build, signing and installation: [docs/INSTALL.md § TV apps](../docs/INSTALL.md#4-tv-apps); the launcher's design: [docs/ARCHITECTURE.md § TV launcher](../docs/ARCHITECTURE.md#2-tv-launcher-tvui).

Releases attach the package as `ambilight-tv-vX.Y.Z.wgt`, built in CI by `scripts/make_package.sh` (`.github/workflows/tv-package.yml`): the launcher with `npm ci && npm run build` in `app/`, the service from `service/Service.csproj` with Tizen.NET.Sdk (`tizen60`, as in VS Code), the hybrid `.wgt` with the Tizen-Core CLI (`tz pack`, as the VS Code extension), signed with the Tizen SDK's default certificate for Apps2Samsung to re-sign.

## How it works

Samsung TVs have a hardware **PPI (Pixel Processing Interface)** inside the video enhancement engine. The native library `libvideoenhance.so` exposes three functions that allow reading average RGB values at arbitrary screen positions:

```c
// Query HW capabilities (block count, block size, screen resolution, delay)
int ppi_ve_get_rgb_measure_condition(VEPPIRgbMeasureInfo_t *info);

// Set where to measure (x, y in screen coordinates)
int ppi_ve_set_rgb_measure_position(int idx, int x, int y);

// Read the average 10-bit RGB for the 16x16 block at that position
int ppi_ve_get_rgb_measure_pixel(int idx, VEPPIRgbMeasure_t *rgb);
```

This is the same mechanism that Samsung's **Hue Sync** app uses internally — discovered by decompiling `Tizen.TV.System.ContentAnalysis.dll`, the .NET wrapper Samsung provides to partner apps. We bypass the managed wrapper and call `libvideoenhance.so` directly via dlopen/P/Invoke. The full story is in [docs/RESEARCH.md](../docs/RESEARCH.md).

### Capture loop

The hardware has a limited number of measurement slots (2 on tested TVs). To sample all edge points, the service iterates through them in batches, setting the next batch's positions while the current results are read:

```
set positions for batch 0, sleep(delay)
loop:
    for each batch:
        read_pixel(0..N-1) -> RGB         -- results for the current batch
        set_position(0..N-1, next batch)  -- start measuring the next one
        sleep(delay)                      -- wait for HW to measure
    hand the frame to the outputs (ESP32 UDP, HyperHDR)
```

### Performance

The bottleneck is the hardware measurement delay: after setting a position, the video processor needs **20 ms** to average the block. Shorter delays return garbage.

| Delay | Points | Batches (2 slots) | Frame time | FPS |
|-------|--------|-------------------|------------|-----|
| 20 ms | 14 (current: 4 + 3 + 4 + 3) | 7 | ~140 ms | ~7 |
| 20 ms | 50 (first prototype) | 25 | ~500 ms | ~2 |

More points give finer spatial detail at a lower frame rate. Since the ESP32 interpolates between points and smooths transitions, a few points per edge are usually enough.

### Tuning

The capture delay can be changed per TV on the launcher's *Diagnostics* screen (*Capture timing*, saved on the TV); its default is 20 ms, 35 ms on an S90C (`ModelCaptureDelays`). Sample point counts, edge inset and the default delays are compile-time constants in `service/Config.cs`; their defaults and effects are listed in [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md#tv-service-tvserviceconfigcs--compile-time-constants). The top and bottom points sit 330 px in (`EdgeInsetTopBottomPx`), below the ~277 px letterbox bars of 2.39:1 films on a 4K panel.

### Measured HW parameters (Samsung 4K TV, Tizen 9.0, SDP)

| Parameter       | Value     |
|-----------------|-----------|
| Screen          | 3840x2160 |
| Block size      | 16x16 px  |
| Blocks per cycle| 2         |
| HW delay        | 20ms      |

## Files

```
service/
  Service_App.cs      App lifecycle, outputs, HTTP event log
  Capture.cs          HW PPI capture loop via libvideoenhance.so → EdgeFrame
  CaptureLoop.cs      Runs one capture on its own thread: retries, pause / resume, re-init
  CaptureSources.cs   Runs the captures side by side (hardware, video plane, screen), status of each
  FrameArbiter.cs     Picks whose frames reach the outputs: ranking, stale captures, blanking
  NativeCaptureSources.cs  The hardware capture, the video plane and the screen as CaptureSources sources
  ProcessStats.cs     RSS, CPU and per-thread CPU from /proc for the Resources log line
  SecVideoPlane.cs    Video-plane capture via libvideo-capture (loads the libtzcapturec stub)
  SecScreenCapture.cs Screen capture via libsec-video-capture (#55): guarded buffers, ARM32 only
  CrashGuard.cs       Keeps a capture that took the service down off until the next version
  GuardedBuffer.cs    Native buffers with guard bands for the software captures
  PictureFrame.cs     The video's downsampled full frame for HyperHDR (#74)
  HyperHdrFeed.cs     Decides whether HyperHDR gets the edges or the full frame
  VideoPlaneCapture.cs  Software capture loop (video plane, screen): frames, "no picture", failures → EdgeFrame
  Nv12EdgeSampler.cs  NV12 frame → the same edge samples as the hardware capture
  native/             libtzcapturec stub: C source, build.sh, check.sh (output in res/)
  Discovery.cs        Background UDP discovery of ESP32s / tools/server.py
  ServiceStatus.cs    Capture state + JSON for the launcher's status
  ServiceCommands.cs  Launcher commands: pause, resume, rediscover, set-outputs, set-capture
  StatusPort.cs       Local message port the launcher polls for status and sends commands to
  Esp32Output.cs      UDP frames to discovered ESP32s
  HyperHdrOutput.cs   HyperHDR FlatBuffers client (see docs/HYPERHDR.md)
  HyperHdrProtocol.cs FlatBuffers messages, written by hand against HyperHDR's schema
  EdgeImage.cs        Edge samples → small RGB image for HyperHDR
  OutputConfig.cs     Parses res/ambilight.json
  EdgeFrame.cs        One frame of edge samples
  Config.cs           Ports, discovery timing, sample points, edge inset, default delays
  CaptureSettings.cs  Capture delay: this model's default, the one saved with set-capture
  SettingsFile.cs     Atomic writes of the files the commands save
  res/ambilight.json  Output settings — edit before building
  res/libtzcapturec.so  The stub, built by native/build.sh
  tizen-manifest.xml  Manifest: on-boot service, contentanalysis privilege

app/
  src/App.tsx         Shell: section rail, the one mounted screen, remote keys, status poll
  src/screens/        Home (controls, style, status, problem banner), Diagnostics (with the live preview), Test pattern, placeholders
  src/data/           Service message port, ESP32 HTTP API, desktop mock (wire types and clients: @ambilight/protocol)
  src/style.css       Rail, header, footer, screen grids; cards, controls and status come from @ambilight/ui (TV density)
  vite.config.ts      Builds into ../ui for Chromium M69 (Tizen 5.5)

ui/
  index.html, assets/ Built by app/ (gitignored)
  config.xml          Web app manifest (application.launch, internet; network access to the controllers)
  tizen_web_project.yaml  Declares ../service as a dependency → hybrid package
```

## Privilege

The service manifest includes `http://developer.samsung.com/privilege/contentanalysis`, which Samsung lists as a partner privilege. In Developer Mode a regular **Public** Samsung distributor certificate bound to the TV's DUID is enough — see [docs/INSTALL.md](../docs/INSTALL.md#42-connect-and-create-a-certificate).
