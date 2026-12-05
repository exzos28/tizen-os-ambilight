# Screen Capture Research — Samsung Tizen TV

## Goal
Obtain approximate edge colors from the screen (for ambilight) programmatically, from inside the TV, without external devices. No full image needed.

## Display architecture
- Platform: Samsung SDP (not Exynos), Tizen 9.0
- DRM: 3 cards (`/dev/dri/card0..2`), single connector `card0-LVDS-1` (internal panel)
- No writeback connector, no `/dev/fb*`
- V4L2: MFC decoders (video10-14), HDMI inputs (video20-22,24), scaler/encoder (video30-33,40), JPEG (video50), tuner (video60-63)
- Video layer in secure memory (TrustZone TZASC)

## Working solution: libvideoenhance.so (HW PPI)

### How we found it
Decompiled Hue Sync (.NET DLLs: HueSyncService.dll, HueSync.dll) and discovered:
- Hue Sync uses the `Tizen.TV.System.ContentAnalysis` API
- This API wraps `libvideoenhance.so` (HW capture) and `libcapi-video-capture.so` (SW capture)
- HW capture uses PPI (Pixel Processing Interface) — direct hardware access to the video processor

### API (3 functions in libvideoenhance.so)

```c
// 1. Query HW capabilities
int ppi_ve_get_rgb_measure_condition(VEPPIRgbMeasureInfo_t *info);
// Returns: measureBlockCnt (blocks per cycle), measureBlockWidth/Height,
//          measureFullWidth/Height (3840x2160), measureDelay (20ms)

// 2. Set measurement position
int ppi_ve_set_rgb_measure_position(int idx, int x, int y);

// 3. Read average RGB at position
int ppi_ve_get_rgb_measure_pixel(int idx, VEPPIRgbMeasure_t *rgb);
// Returns: mean_R, mean_G, mean_B — 10-bit (0-1023)
```

Alternative symbol names: `ve_get_rgb_measure_condition`, `ve_set_rgb_measure_position`, `ve_get_rgb_measure_pixel`.

### Data structures

```c
struct VEPPIRgbMeasureInfo_t {
    int measureBlockCnt;    // blocks per cycle (2 on our TV)
    int measureBlockWidth;  // block width (16)
    int measureBlockHeight; // block height (16)
    int measureDelay;       // delay between set and get (20ms)
    int measureFullWidth;   // full screen width (3840)
    int measureFullHeight;  // full screen height (2160)
};

struct VEPPIRgbMeasure_t {
    int mean_R, mean_G, mean_B; // average RGB within the block, 10-bit (0-1023)
    int lowInputLagOnOff;
};
```

### First prototype

```
[libvideoenhance.so] — hardware PPI in the video processor
        | dlopen + P/Invoke
[Our service (Capture.cs)] — .NET Tizen service
  - Places 50 sample points along edges (16 top + 9 right + 16 bottom + 9 left)
  - Reads 2 points per cycle (blocksPerCycle=2), 20ms per cycle
  - 25 cycles x 20ms = 500ms per frame ~ 2 FPS
  - Sends RGB data via UDP
        | UDP
[server.py] — desktop GUI ambilight visualization
```

The current version samples 14 points (4 per horizontal edge, 3 per vertical) for ~7 FPS and lets the ESP32 interpolate between them — see [ARCHITECTURE.md](ARCHITECTURE.md#capture-pipeline-capturecs).

### Hardware availability

Even on models that export these functions from `libvideoenhance.so`, availability of the measurement block depends on the SoC. On a Q6F (Q4 Lite processor) `ppi_ve_get_rgb_measure_condition` returns an error, so this method does not work there ([#2](https://github.com/exzos28/tizen-os-ambilight/issues/2)). A software fallback through `libcapi-video-capture.so` was looked at and is blocked for now: on that TV the library is present but fails to load from a service app, and it only exports C++ `VideoCapture` methods, which would need a native C shim rather than P/Invoke.

### Measured TV parameters
- Resolution: 3840x2160 (4K)
- Measurement block: 16x16 pixels
- Blocks per cycle: 2
- Delay: 20ms
- Privilege: `http://developer.samsung.com/privilege/contentanalysis` (Samsung partner)

## Hue Sync internals (decompiled)

### Hue Sync Service (package: 2hy8Y93qcx)
- Path: `/opt/usr/apps/2hy8Y93qcx/`
- Type: .NET Tizen service-application, on-boot=true
- DLLs: `HueSyncService.dll`, `EDK.dll` (Hue Entertainment SDK), `Common.dll`, `ClipV2.dll`, `HueStreamClient.dll`
- Uses `Tizen.TV.System.ContentAnalysis` for capture (not DataControl as initially assumed)
- DataControl is used only for state/settings exchange with tvsensor-iot-service

Key privileges:
- `http://developer.samsung.com/privilege/contentanalysis` — Samsung partner API
- `http://developer.samsung.com/privilege/contentsinfo`

ContentAnalysis wrapper location: `/usr/share/dotnet.tizen/framework/Tizen.TV.System.ContentAnalysis.dll`

### tvsensor-iot-service (Samsung native service)
- Path: `/opt/usr/apps/com.samsung.tv.tvsensor-iot-service/bin/tvsensor-iot-service`
- Type: native C++ binary, runs as `owner`
- Captures via MDE Framework, forwards to Hue Sync via DataControl

Dependencies:
- `libcapi-mde-framework-tv.so` — Media Display Engine Framework
- `libcapi-screen.so.0` — Screen API
- `libcapi-media-camera.so.0` — Camera API
- `libdata-control.so.0` — DataControl (IPC with Hue Sync)

### MDE Framework
```
[mde-framework] PID 3693
  - Central IPC hub (pub/sub via MDEF protocol)
  - Plugins: /usr/lib/mde-framework/libmde-service-*.so
  - Services: camera.videocapture, camera.imagecapture, etc.
```

## Rejected approaches

### MDEF Protocol Client
`libcapi-mde-framework-tv.so` — protocol_create returns handle=0, subscribe returns error 3.
Library contains mdef_service_* (for providers) but no notification callback for clients.

### DataControl (impersonating Hue Sync)
Requires app ID `com.lighting.HueSyncService` + package `2hy8Y93qcx`. Author certificate mismatch blocks installation. tvsensor-iot-service hardcodes the Hue Sync app ID for data_control_map_set.

### DRM/KMS planes
Secure video plane is inaccessible — TrustZone hardware protection. Non-secure planes only contain the UI overlay.

### HDMI splitter
No external source — content comes from built-in TV apps.

### screen-analysis ecosystem (AI/CV)
Services like `screen-analysis-service-manager`, `subtitle-recog-service` etc. are AI consumers — they receive images, not capture them.

### CVE-2025-4632
Path traversal in Samsung MagicINFO 9 Server (digital signage). Unrelated to Tizen OS.

## TV internals

```
/dev/dri/card0, card1, card2
/dev/video10-14    — sdp-mfc-dec
/dev/video20-22,24 — sdp-hdmi, inputs
/dev/video28       — hdmi_switch
/dev/video30-33    — sdp-hen-enc
/dev/video40       — unknown
/dev/video50-51    — sdp-jpeg, sdp-dvde-dec
/dev/video60-63    — TZTV TUNER

D-Bus (system):
  screend.message, screend.powercontrol
  com.samsung.TVService.Signal.tvs1.*

vconf:
  memory/screen_analysis/state = 0
  memory/tdm_video/playback_info_scaler_0..3
```


## AU9000 legacy frame capture (Tizen 6.0)

On UE50AU9000UXRU (2021), firmware T-NKLADEUC-2330.2, none of the three RGB
measurement symbols is exported by `libvideoenhance.so`, including the `ppi_ve_`,
`ve_` and `cs_ve_` aliases ([#54](https://github.com/exzos28/tizen-os-ambilight/issues/54)).
This is a different failure from a present PPI interface returning zero measurement slots.

### Library and ABI

`libvideo-capture-impl-sec.so` fails to load because access to its `libtzcapturec.so`
dependency is denied, even in a Samsung Partner-signed service. However, the distinct
older library `libsec-video-capture.so.0` loads and exports a callable C entry point:

```c
int secvideo_api_capture_screen(int requested_width, int requested_height, void *info);
```

The ARM32 call layout was inspected in this TV's library and exercised in a separate
signed diagnostic app. The older C API is also documented by another implementation
in [HyperTizen PR #8](https://github.com/reisxd/HyperTizen/pull/8). The implementation
here was written independently; no source code from that GPL project was incorporated.

| Byte offset | ARM32 field |
|---|---|
| 0, 4 | Caller-supplied Y and UV buffer capacities, 32-bit integers |
| 8, 12 | Returned width and height, 32-bit integers |
| 16, 20 | Caller-supplied Y and UV pointers, 32-bit |
| 24 | Returned format; 0 was observed for tightly packed NV12 |
| 28 | Protected/status flag; 0 on the tested sources |

Firmware writes additional fields through offset 60, including a timestamp. A 36-byte
interop struct is therefore too short. `LegacyCapture` reserves a 128-byte header,
1 MiB Y buffer and 2 MiB UV buffer with guard regions. These capacities deliberately
exceed the requested 320 × 180 image. Unexpected dimensions, format or guard changes
fail capture and disable further native calls for the process. A nonzero return fails
capture; return -4 or a nonzero protected flag is reported as protected content unavailable.

The observed chroma ordering is U,V (NV12), and known UI patches matched full-range
BT.601 conversion. Only the edge patches are converted, rather than a full RGB image.
The fallback is restricted to ARM32 AU9000 model codes and only runs when the existing
RGB exports are missing. No root access, firmware changes, device configuration or
additional privileges are used.

### Real-TV validation

Testing used a separate package so the installed Ambilight remained intact. The service
was signed with a Samsung Partner certificate and ran on the TV's .NET 3.1 runtime.

- A first 320 × 180 frame returned 0 in 37 ms. Twelve repeated native captures returned 0;
  header and plane guards remained intact.
- Four known color quadrants and a later permutation were captured in the correct positions,
  verifying changing frames, U/V ordering and clockwise edge output.
- A local, unprotected H.264 SDR video played through the TV's HTML5 video element was
  captured while its playback timestamp advanced. This verifies a decoded video source
  as well as UI; it does not establish support for other video paths.
- The complete fork service sent valid 44-byte ESP32 UDP frames (4 horizontal and 3
  vertical samples per side) to a desktop receiver at about 8.3 fps, with zero failed reads
  or UDP send errors during an uninterrupted run of more than 4,000 frames (over eight minutes). The physical LED controller was not tested.
- Three pause/resume cycles stopped the frame counter while paused and resumed with no
  failed attempts. Changing the saved delay 20 → 100 → 20 ms changed the observed frame
  interval 120 → 200 → 120 ms without reinitializing capture.
- Unit tests cover full-range conversion, measured red/blue fixtures, edge orientation
  and malformed plane dimensions. The service builds against Tizen API 6 references.

Protected streaming apps, HDMI inputs, broadcast TV, HDR and other AU9000 firmware versions
have **not** been verified. This is not a claim of DRM capture support. The fallback obeys
capture errors and does not attempt to remove protection. PPI hardware facts in Diagnostics
remain unavailable on this backend; frame status and live preview use the normal interface.
