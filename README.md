# Tizen OS Ambilight

**Ambilight for Samsung TVs, straight from the video processor.** No HDMI splitter, no camera.

[![Release](https://img.shields.io/github/v/release/exzos28/tizen-os-ambilight?style=flat-square)](https://github.com/exzos28/tizen-os-ambilight/releases/latest) [![Build](https://img.shields.io/github/actions/workflow/status/exzos28/tizen-os-ambilight/build.yml?branch=main&style=flat-square&label=build)](https://github.com/exzos28/tizen-os-ambilight/actions/workflows/build.yml) [![License](https://img.shields.io/github/license/exzos28/tizen-os-ambilight?style=flat-square)](LICENSE)

![Ambilight in action](docs/media/demo.gif)

> [!TIP]
> **Want one behind your TV?** Follow the **[step-by-step build guide →](docs/BUILDING.md)**: parts, wiring, flashing and setup, with pictures. Already have HyperHDR and WLED or Hue? The guide covers that too, with no soldering.

## How it works

```mermaid
flowchart LR
  subgraph TV["Samsung TV"]
    direction TB
    VP["Video processor<br/><small>measures edge colors after decoding, DRM too</small>"]
    SVC["Service<br/><small>14 samples · ~7 fps</small>"]
    APP["TV app<br/><small>on/off · brightness · status</small>"]
    VP --> SVC
    APP <-. MessagePort .-> SVC
  end
  PHONE["Phone<br/><small>controller web app</small>"]
  ESP["ESP32<br/><small>interpolate · color-correct · smooth</small>"]
  STRIP["LED strip<br/><small>WS2811 · 12 V</small>"]
  HH["HyperHDR<br/><small>optional</small>"]
  SVC -- "UDP frames" --> ESP
  APP -- "HTTP" --> ESP
  PHONE -- "HTTP" --> ESP
  ESP --> STRIP
  SVC -. "TCP" .-> HH
```

The TV finds its controllers on its own. [Architecture](docs/ARCHITECTURE.md) · [Protocol](protocol/README.md) · [How the capture API was found](docs/RESEARCH.md)

## Screens

<p>
  <img src="docs/media/tv-home@2x.png" width="49%" alt="TV app home: lighting switch, brightness, mode, style presets, status">
  <img src="docs/media/tv-home-problem@2x.png" width="49%" alt="TV app when the controller stops answering: the problem and a Search now button on top">
</p>
<p>
  <img src="docs/media/web-ui-home@2x.png" width="195" alt="Controller web app on a phone: lighting switch, brightness, mode and static colors, live status">
  <img src="docs/media/web-ui-layout@2x.png" width="195" alt="Controller web app on a phone: strip layout with the sides in their preview colors, LEDs per side">
</p>

## Supported TVs

The app installs on Tizen 5.5 and later (2020+ TVs). Capture also needs the picture-measurement hardware that Samsung opened for Hue Sync, so not every model has it.

| Model | Year | Tizen | Status |
|---|---|---|---|
| S95H · S90H · S85H | 2026 | 9.0 – 10.0 | ✅ Confirmed support [#36](https://github.com/exzos28/tizen-os-ambilight/issues/36) [#35](https://github.com/exzos28/tizen-os-ambilight/issues/35) [#56](https://github.com/exzos28/tizen-os-ambilight/issues/56) |
| M60H | 2026 | — | ⏳ Waiting for verification [#60](https://github.com/exzos28/tizen-os-ambilight/issues/60) |
| QN90D · QN92D · Q70D · Q60D · S85D · DU8070² | 2024 | 8.0 – 9.0 | ✅ Confirmed support [#46](https://github.com/exzos28/tizen-os-ambilight/issues/46) [#78](https://github.com/exzos28/tizen-os-ambilight/issues/78) [#82](https://github.com/exzos28/tizen-os-ambilight/issues/82) |
| DU7175 | 2024 | — | ⏳ Waiting for verification [#67](https://github.com/exzos28/tizen-os-ambilight/issues/67) |
| S90C | 2023 | 7.0 | ✅ Confirmed support [#15](https://github.com/exzos28/tizen-os-ambilight/issues/15) |
| S95B | 2022 | 6.5 | ✅ Confirmed support [#14](https://github.com/exzos28/tizen-os-ambilight/issues/14) |
| Q8FA | — | — | ✅ Confirmed support [#63](https://github.com/exzos28/tizen-os-ambilight/issues/63) |
| BU8000 | 2022 | 6.5 | ⏳ Waiting for verification [#16](https://github.com/exzos28/tizen-os-ambilight/issues/16) |
| AU7002 · Q60A · QN90A · The Frame LS03A | 2021 | 6.0 | ✅ Confirmed support¹ [#61](https://github.com/exzos28/tizen-os-ambilight/issues/61) [#57](https://github.com/exzos28/tizen-os-ambilight/issues/57) [#47](https://github.com/exzos28/tizen-os-ambilight/issues/47) [#85](https://github.com/exzos28/tizen-os-ambilight/issues/85) |
| AU9000 · AU7600 | 2021 | 6.0 | ⏳ Waiting for verification [#54](https://github.com/exzos28/tizen-os-ambilight/issues/54) [#45](https://github.com/exzos28/tizen-os-ambilight/issues/45) |
| Q80T · TU8079 | 2020 | 5.5 | ✅ Confirmed support¹ [#62](https://github.com/exzos28/tizen-os-ambilight/issues/62) [#37](https://github.com/exzos28/tizen-os-ambilight/issues/37) |
| Q90T · TU8500 | 2020 | 5.5 | ⏳ Waiting for verification [#38](https://github.com/exzos28/tizen-os-ambilight/issues/38) [#80](https://github.com/exzos28/tizen-os-ambilight/issues/80) |
| Q6F | — | — | ⏳ Waiting for verification [#2](https://github.com/exzos28/tizen-os-ambilight/issues/2) |

¹ Since [v1.5.0](https://github.com/exzos28/tizen-os-ambilight/releases/tag/v1.5.0), installed with a Partner certificate. The app reads the video itself on these TVs, so menus, this app and protected video (Netflix, HDMI with HDCP) stay dark.

² Works with *Diagnostics* → *Capture timing* set to 35 ms; at the default 20 ms single LEDs jump on a still picture.

[Install the app](#install-the-tv-app) — its home screen tells you whether your TV works. [Report it](docs/CONTRIBUTING.md) either way.

## Get started

```mermaid
flowchart LR
  A["1 · Build<br/><small>ESP32 + strip + PSU</small>"] --> B["2 · Flash<br/><small>Wi-Fi via the ambilight-setup hotspot</small>"]
  B --> C["3 · Calibrate<br/><small>in the controller's web app</small>"]
  C --> D["4 · Install the TV app<br/><small>Apps2Samsung, or build it</small>"]
```

**[Build guide](docs/BUILDING.md)** · [Hardware](docs/HARDWARE.md) · [Installation](docs/INSTALL.md) · [Updating the firmware](docs/UPDATING.md) · [Latest release](https://github.com/exzos28/tizen-os-ambilight/releases/latest)

## Install the TV app

The quickest way is [Apps2Samsung](https://github.com/Apps2Samsung/Apps2Samsung): no Tizen Studio, no build.

1. Turn on Developer Mode on the TV: open **Apps**, press **1 2 3 4 5** on the remote, switch *Developer mode* on and enter the IP of the computer or phone running Apps2Samsung as *Host PC IP*. Restart the TV: hold the power button for ~5 s.
2. Open Apps2Samsung on that computer or phone (same network as the TV) and pick the TV.
3. Find **Tizen OS Ambilight** in the catalog and press *Install*. The first install asks you to sign in to Samsung once to create a certificate for your TV.
4. Open **Ambilight** on the TV and press **Start** in the banner. From then on the service starts by itself when the TV boots.

Installed it from VS Code before? Delete it on the TV first: a package signed with another certificate can't be installed over it. A release `.wgt`, TV-Store, building from source: [Installation § TV apps](docs/INSTALL.md#4-tv-apps).

## More

[Networking](docs/NETWORKING.md) · [HyperHDR](docs/HYPERHDR.md) · [TV apps](tv/README.md) · [UI kit](packages/ui/README.md) · [Tools](tools/README.md) · [Contributing](docs/CONTRIBUTING.md) · MIT [License](LICENSE)

<sub>Created for educational purposes through reverse engineering. No responsibility is assumed for any use of this code, including violations of third-party terms of service or damage to equipment. Use at your own risk.</sub>
