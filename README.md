# AmbiWLED

**Ambilight for Samsung TVs, straight from the video processor.** No HDMI splitter, no camera.

This is a fork of [exzos28/tizen-os-ambilight](https://github.com/exzos28/tizen-os-ambilight). The difference: instead of the custom ESP32 firmware, the strip runs on a stock [WLED](https://kno.wled.ge/) controller, and the TV does the layout and color processing itself ([WLED.md](docs/WLED.md)).



![Ambilight in action](docs/media/demo.gif)

> [!TIP]
> **Want one behind your TV?** Follow the **[step-by-step build guide →](docs/BUILDING.md)**: parts, wiring, flashing and setup, with pictures. Already have HyperHDR and WLED or Hue? The guide covers that too, with no soldering.

## How it works

```mermaid
flowchart LR
  subgraph TV["Samsung TV"]
    direction TB
    VP["Video processor<br/><small>measures edge colors after decoding, DRM too</small>"]
    SVC["Service<br/><small>14 samples · layout · color-correct · smooth</small>"]
    APP["TV app<br/><small>on/off · brightness · status</small>"]
    VP --> SVC
    APP <-. MessagePort .-> SVC
  end
  WLED["WLED controller<br/><small>ESP32 or ESP8266</small>"]
  STRIP["LED strip<br/><small>WS2811 · 12 V</small>"]
  HH["HyperHDR<br/><small>optional</small>"]
  SVC -- "DDP · UDP 4048" --> WLED
  SVC -- "HTTP on/off" --> WLED
  WLED --> STRIP
  SVC -. "TCP" .-> HH
```

The TV finds its controllers on its own. [Architecture](docs/ARCHITECTURE.md) · [Protocol](protocol/README.md) · [How the capture API was found](docs/RESEARCH.md)

## Screens

<p>
  <img src="docs/media/tv-home@2x.png" width="49%" alt="TV app home: lighting switch, brightness, mode, style presets, status">
  <img src="docs/media/tv-home-problem@2x.png" width="49%" alt="TV app when the controller stops answering: the problem and a Search now button on top">
</p>

## Supported TVs

The app installs on Tizen 5.5 and later (2020+ TVs). Capture also needs the picture-measurement hardware that Samsung opened for Hue Sync, so not every model has it.

| Model | Year | Tizen | Status |
|---|---|---|---|
| S95H | 2026 | 9.0 | ✅ [#36](https://github.com/exzos28/tizen-os-ambilight/issues/36) |
| S90H | 2026 | 10.0 | ✅ [#35](https://github.com/exzos28/tizen-os-ambilight/issues/35) |
| QN90D · QN92D · Q60D | 2024 | 8.0 – 9.0 | ✅ |
| S90C | 2023 | 7.0 | ✅ [#15](https://github.com/exzos28/tizen-os-ambilight/issues/15) |
| S95B | 2022 | 6.5 | ✅ [#14](https://github.com/exzos28/tizen-os-ambilight/issues/14) |
| BU8000 | 2022 | 6.5 | ❌ [#16](https://github.com/exzos28/tizen-os-ambilight/issues/16) |
| Q90T | 2020 | 5.5 | ❌ [#38](https://github.com/exzos28/tizen-os-ambilight/issues/38) |
| Q6F | — | — | ⚠️ [#2](https://github.com/exzos28/tizen-os-ambilight/issues/2) |

[Install the app](#install-the-tv-app) — its home screen tells you whether your TV works. [Report it](docs/CONTRIBUTING.md) either way.

## Get started

```mermaid
flowchart LR
  A["1 · Build<br/><small>ESP32 + strip + PSU</small>"] --> B["2 · Flash WLED<br/><small>Wi-Fi via the WLED-AP hotspot</small>"]
  B --> C["3 · Install the TV app<br/><small>Apps2Samsung, or build it</small>"]
  C --> D["4 · Calibrate<br/><small>Strip layout on the TV</small>"]
```

**[Build guide](docs/BUILDING.md)** · [Hardware](docs/HARDWARE.md) · [Installation](docs/INSTALL.md) · [Latest release](https://github.com/exzos28/tizen-os-ambilight/releases/latest)

## Install the TV app

The quickest way is [Apps2Samsung](https://github.com/Apps2Samsung/Apps2Samsung): no Tizen Studio, no build.

1. Turn on Developer Mode on the TV: open **Apps**, press **1 2 3 4 5** on the remote, switch *Developer mode* on and enter the IP of the computer or phone running Apps2Samsung as *Host PC IP*. Restart the TV: hold the power button for ~5 s.
2. Open Apps2Samsung on that computer or phone (same network as the TV) and pick the TV.
3. Find **AmbiWLED** in the catalog and press *Install*. The first install asks you to sign in to Samsung once to create a certificate for your TV.
4. Open **AmbiWLED** on the TV and press **Start** in the banner. From then on the service starts by itself when the TV boots.

Installed it from VS Code before? Delete it on the TV first: a package signed with another certificate can't be installed over it. A release `.wgt`, TV-Store, building from source: [Installation § TV apps](docs/INSTALL.md#4-tv-apps).

## More

[Networking](docs/NETWORKING.md) · [HyperHDR](docs/HYPERHDR.md) · [TV apps](tv/README.md) · [UI kit](packages/ui/README.md) · [Tools](tools/README.md) · [Contributing](docs/CONTRIBUTING.md) · MIT [License](LICENSE)

<sub>Created for educational purposes through reverse engineering. No responsibility is assumed for any use of this code, including violations of third-party terms of service or damage to equipment. Use at your own risk.</sub>
