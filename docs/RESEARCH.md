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

The functions exist in `libvideoenhance.so` on every tested model, but the measurement block itself depends on the SoC. On a Q6F (Q4 Lite processor) `ppi_ve_get_rgb_measure_condition` returns an error, so this method does not work there ([#2](https://github.com/exzos28/tizen-os-ambilight/issues/2)). A software fallback through `libcapi-video-capture.so` was looked at and is blocked for now: on that TV the library is present but fails to load from a service app, and it only exports C++ `VideoCapture` methods, which would need a native C shim rather than P/Invoke.

### Measured TV parameters
- Resolution: 3840x2160 (4K)
- Measurement block: 16x16 pixels
- Blocks per cycle: 2
- Delay: 20ms
- Privilege: `http://developer.samsung.com/privilege/contentanalysis` (Samsung partner)

## Video-plane capture (libvideo-capture)

The fallback for TVs without the hardware PPI ([ARCHITECTURE.md](ARCHITECTURE.md#video-plane-capture)).

- **Source**: Hue Sync's `Tizen.TV.System.ContentAnalysis` has a software capture next to the PPI
  one (`SwCaptureControl`): `secvideo_api_capture_video_main(960, 540, &param)` from
  `libcapi-video-capture.so` / `libvideo-capture.so.0.1.0`, Y and C buffers of 518400 bytes each,
  NV12, converted with BT.601 limited-range integer math. The managed wrapper checks the
  `contentanalysis` privilege (Cynara), so the service calls the library directly.
- **`secvideo_capture_param`** (32-bit): `0x00` uYSize, `0x04` uCSize, `0x08` ret_width,
  `0x0c` ret_height, `0x10` pYAddr, `0x14` pCAddr, `0x18` no_lock_no_copy, `0x1c` color_format,
  `0x20` protected_on, `0x24` 3D mode, `0x28` ret_interlaced, `0x2c` ret_y_pitch,
  `0x30` ret_c_pitch, then a 64-bit timestamp and more (alignment unverified, unused). Only the
  four fields Samsung's code sets are written.
- **Codes**: `0` frame; `-1` no picture (menus, apps, ~0.75 s gaps every 20–40 s in playback);
  `-4` protected video; `-95` the implementation (`libvideo-capture-impl-sec`) isn't loaded.
- **`-95` on Tizen 6.0 / 8.0**: `libvideo-capture-impl-sec.so` needs `libtzcapturec.so`, which an
  app gets EPERM for. Its `TZCAPTURE_*` functions are only used for protected content; ordinary
  capture is DRM ioctls on `/dev/dri/card1`. A stub of that soname loaded `RTLD_GLOBAL` before the
  implementation satisfies the loader. The implementation is in `/prd/usr/lib` on Tizen 8 and
  `/usr/lib/libvideo-capture-impl-sec.so.0.1.0` on 2021 TVs. This also explains the Q6F failure
  above.
- **Reported working elsewhere**: 2021 QN800A and Q70A (Tizen 6.0; ~22 ms per call from the TV's
  own apps, ~57 ms over HDMI, SDR plane), 2023 S90C (Tizen 8, ~33 ms), 2020 TU7000 (Tizen 5.5,
  without the stub; reports 0×0 every other call). The plane is PQ on a 2025 S84F (Tizen 9).
  Protected video in the TV's own apps returns `-4`; HDCP sources over HDMI were captured.
- **Caveats reported**: a Partner certificate is required (a 2024 QN92D captures with a Public
  one); after standby a 2021 TV only captured again after a cold boot; killing a process mid-call
  can leave the TV's scaler stuck until reboot.

Credit: the stub, the `-95` diagnosis and the per-model findings come from
[TizenAmbilight](https://github.com/RitwickVerma/TizenAmbilight) (MIT): PR #17 by tomarsnap, the
2021 path fix by rikels, reports by lcshmn and nemus-viride in issue #2.

## Screen capture (libsec-video-capture)

The capture of last resort ([ARCHITECTURE.md](ARCHITECTURE.md#screen-capture)). Found, mapped and
tested by the owner of a UE50AU9000UXRU (2021, Tizen 6.0, firmware T-NKLADEUC-2330.2) in
[#55](https://github.com/exzos28/tizen-os-ambilight/pull/55), whose notes follow.

On that TV none of the three RGB measurement symbols is exported by `libvideoenhance.so`,
including the `ppi_ve_`, `ve_` and `cs_ve_` aliases
([#54](https://github.com/exzos28/tizen-os-ambilight/issues/54)), and
`libvideo-capture-impl-sec.so` failed to load because its `libtzcapturec.so` dependency was denied
(the stub of the video-plane capture above wasn't tried there). The distinct older library
`libsec-video-capture.so.0` loads and exports a callable C entry point:

```c
int secvideo_api_capture_screen(int requested_width, int requested_height, void *info);
```

The ARM32 call layout was inspected in that TV's library and exercised in a separate signed
diagnostic app. The older C API is also described by another implementation in
[HyperTizen PR #8](https://github.com/reisxd/HyperTizen/pull/8); the code here was written
independently, with no source from that GPL project.

| Byte offset | ARM32 field |
|---|---|
| 0, 4 | Caller-supplied Y and UV buffer capacities, 32-bit integers |
| 8, 12 | Returned width and height, 32-bit integers |
| 16, 20 | Caller-supplied Y and UV pointers, 32-bit |
| 24 | Returned format; 0 for tightly packed NV12 (HyperTizen's notes: 1 = 4:2:2, 2 = 4:4:4, 3 = none) |
| 28 | A flag, 0 on the tested sources (HyperTizen's notes: unknown) |

The firmware writes more fields up to offset 60, a timestamp among them, so a 36-byte interop
struct is too short: the service reserves a 128-byte header, a 1 MiB Y and a 2 MiB UV buffer, each
with guard bands, well over the requested 320 × 180. The chroma is U, V (NV12), and known UI
patches matched full-range BT.601. HyperTizen also lists `secvideo_api_capture_screen_video_only`
and `secvideo_api_capture_screen_unlock` and reads `-1` as a wrong parameter or the capture lock,
`-4` as DRM (not verified here).

Validation on the AU9000, with a separate Partner-signed package on the TV's .NET 3.1 runtime:

- A first 320 × 180 frame returned 0 in 37 ms; twelve repeated captures returned 0 with the header
  and plane guards intact.
- Four known color quadrants and a later permutation came back in the right places (changing
  frames, U / V order, clockwise edges).
- A local, unprotected H.264 SDR video in the TV's HTML5 video element was captured while it
  played: a decoded video source as well as UI.
- More than 4,000 frames over eight minutes at about 8.3 fps, with no failed reads or UDP errors;
  three pause / resume cycles.

Protected streaming apps, HDMI, broadcast TV, HDR, other firmware and other models have **not**
been verified.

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
