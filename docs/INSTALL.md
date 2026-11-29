# Installation

End-to-end setup: flash WLED onto the ESP32, connect it to Wi-Fi, install the TV apps, calibrate the strip.

Build the hardware first — see [HARDWARE.md](HARDWARE.md).

## Prerequisites

| What | Why |
|------|-----|
| Chrome or Edge, a USB cable | Flash [WLED](https://kno.wled.ge/) onto the ESP32 with its web installer |
| [Node.js](https://nodejs.org/) 24 and npm | Only to build the TV launcher from `tv/app` yourself |
| [Tizen Studio](https://developer.samsung.com/smarttv/develop/getting-started/setting-up-sdk/installing-tv-sdk.html) or VS Code with the Tizen extension, plus *TV Extensions* and *Samsung Certificate Extension* | Builds, signs and installs the TV apps (not needed with Apps2Samsung) |
| A Samsung account | Required to issue the Samsung certificate for your TV |
| TV and WLED controller on the same LAN | The TV finds WLED by scanning its subnet; guest networks and AP/client isolation block it |

---

## 1. WLED firmware

Open the [WLED web installer](https://install.wled.me/) in Chrome or Edge, connect the ESP32 over USB and press *Install*. No port? Install the *CP210x* or *CH340* USB driver. Won't connect? Hold **BOOT** while connecting.

## 2. Wi-Fi and LED settings

1. After flashing, WLED opens the access point **`WLED-AP`** (password `wled1234`). Join it; the setup page opens at `http://4.3.2.1`.
2. Enter your home network (2.4 GHz) and save. WLED joins it; find it with the WLED app or in the router's client list.
3. In WLED: *Config* → *LED Preferences*: data GPIO **23** (see [HARDWARE.md](HARDWARE.md)), type **WS281x**, the strip's color order (WS2811 is usually **BRG**), length = the total number of pixels. Set the power limit there too if you want one.

Brightness, color correction and smoothing are done by the TV; leave WLED's own effects off. Details: [WLED.md](WLED.md).

## 3. Calibrate the strip

Calibration is on the TV, once the app is installed ([4. TV apps](#4-tv-apps)): AmbiWLED → *Strip layout*.

1. **LEDs per side** — top, right, bottom and left, as seen from the front.
2. **Start corner** — where the strip's data input is (LED 1, shown white).
3. **Direction** — clockwise or counter-clockwise.

The strip shows **top red, right green, bottom yellow, left blue** and LED 1 **white** while you edit. If a side shows the wrong color, the corner or direction is wrong. *Picture* has gamma, saturation, white balance and smoothing; *Outputs* has the WLED host (found automatically) and *Only use first WLED segment*, which makes the TV turn only segment 0 on and off.

## 4. TV apps

The TV side is one **hybrid package** (package ID `AmbiWLEDtv`) with two apps:

| App | Path | Type | Purpose |
|-----|------|------|---------|
| AmbiWLED | `tv/ui/` (source: `tv/app/`) | Web app | Launcher: lighting on/off, brightness, mode, style and status (is this TV supported?) |
| Service | `tv/service/` | .NET service | Captures edge colors, turns them into LED colors and streams them to WLED. Declared with `on-boot="true"` |

`tv/ui/tizen_web_project.yaml` lists `../service` as a dependency, so building the launcher also builds the service and packs both into one package.

Two ways to install: with **Apps2Samsung** from a release, without build tools ([4.0](#40-install-with-apps2samsung)), or **from source** with your own certificate (4.1–4.3).

### 4.0 Install with Apps2Samsung

Every release has the package attached as `ambiwled-tv-vX.Y.Z.wgt`. It is signed with the Tizen SDK's default certificate — a TV only accepts a certificate bound to its own DUID — so it has to be re-signed for your TV. [Apps2Samsung](https://github.com/Apps2Samsung/Apps2Samsung) does that.

1. Turn on Developer Mode with your PC's IP as *Host PC IP* ([4.1](#41-enable-developer-mode-on-the-tv), steps 1–3).
2. In Apps2Samsung, pick the TV, find **AmbiWLED** in the catalog and press *Install*. Or download `ambiwled-tv-vX.Y.Z.wgt` from the [latest release](https://github.com/exzos28/tizen-os-ambilight/releases/latest) and install it as a custom `.wgt`. On the first install it creates a certificate for your TV (Samsung account sign-in in the browser).
3. If the app is already installed from VS Code, delete it on the TV first: a package signed with another certificate can't be installed over it.
4. Continue with [4.4 Start](#44-start).

**TV-Store already on the TV?** Apps2Samsung's TV-Store app installs a file without a PC connection, so *Host PC IP* can stay as it is (e.g. `127.0.0.1` on a rooted TV): open `http://<tv-ip>:8077/upload` on a phone or PC in the same network, send `ambiwled-tv-vX.Y.Z.wgt`, then press **Install on this TV** in TV-Store. Tested on a QN92D (2024): capture, the launcher and streaming work.

Apps2Samsung may pick a Partner certificate because the service starts on boot (`on-boot="true"`). The catalog entry is kept in [packaging/apps2samsung](../packaging/apps2samsung/).

### 4.1 Enable Developer Mode on the TV

1. Open **Apps**, then press **1 2 3 4 5** on the remote (on newer models: Apps → App Settings → 1 2 3 4 5).
2. Turn **Developer mode** on and enter your PC's IP address as **Host PC IP**.
3. Restart the TV fully: hold the power button on the remote for ~5 seconds until the logo appears.
4. The Apps panel now shows **DEVELOP MODE**.

### 4.2 Connect and create a certificate

1. Connect to the TV: *Device Manager* → *Remote Device Manager* → add the TV's IP (or `sdb connect <tv-ip>`).
2. Open *Certificate Manager* → **+** → **Samsung** (not Tizen) → *TV*.
3. Create a new author certificate and sign in with your Samsung account when asked.
4. Create the distributor certificate with privilege level **Public**. With the TV connected, its DUID is added automatically (or read it with `sdb shell 0 getduid`).

A regular Samsung account and a **Public** distributor certificate are enough. The service requests `http://developer.samsung.com/privilege/contentanalysis`, which Samsung lists as a partner privilege, but a Public certificate bound to your TV's DUID installs and runs it in Developer Mode.

### 4.3 Build and install

**Outputs.** By default the service streams to a WLED controller only. To also (or instead) stream to a HyperHDR server, edit `tv/service/res/ambilight.json` before building — see [HYPERHDR.md](HYPERHDR.md).

The projects use the VS Code Tizen extension format (`tizen_web_project.yaml`, `tizen_dotnet_project.yaml`).

1. Build the launcher: `cd tv/app && npm ci && npm run build` — again after every change in `tv/app` or after updating the repository. It writes `index.html` and `assets/` into `tv/ui`, next to `config.xml`; without this step `tv/ui` has no `index.html` and the app won't start.
2. Open the `tv/` folder in VS Code with the Tizen extension and select your Samsung certificate profile as the active signing profile.
3. Build the **`tv/ui`** project — this produces the hybrid package with both apps — and run it on the connected TV.

Don't install a launcher-only `.wgt` (e.g. built with `tizen build-web` + `tizen package -t wgt`): it has the same package ID, so it replaces the hybrid package and removes the service.

If you change the package ID, update it in both manifests and in `tvApp` in `protocol/constants.json` (then `npm run protocol:gen` at the repo root), which the launcher reads.

To work on the launcher without a TV, run `npm run dev` in `tv/app` and open the printed URL: outside the TV it runs against a built-in mock (`?state=ok|lost|none|off|unsupported`).

### 4.4 Start

The service starts on its own when the TV boots, about a minute after power-on (Tizen starts background services late in the boot). After the first install, open **AmbiWLED** on the TV and press **Start** in the banner. The service waits 2 s, looks for WLED on its subnet and starts streaming to it. The strip should follow the picture within a few seconds.

Home in **AmbiWLED** shows whether everything works, turns the lighting on and off, sets the brightness, switches between following the picture and a static color, and picks the style: *Movies* (calm and slow), *Everyday*, *Music* (lively) or *Games* (fast) — on every controller at once. If something is wrong, a banner on top says what and offers the fix when there is one (*Start*, *Search now*). *Test pattern* (on *Diagnostics*, under the live preview) shows patterns to check the strip and its calibration (a color wheel the strip should follow, solid colors, the sides, a chase around the edge, a grey ramp and more); ◀ ▶ switch them, OK or Back close it. Back exits the app.

The service keeps looking for controllers in the background (new ones and IP changes are picked up within ~30 s); *Search now* probes immediately.

---

## Factory reset

WLED: *Config* → *Security & Updates* → *Factory reset*. The TV's own settings (layout, picture) stay on the TV.

## Logs

| Source | How to read |
|--------|-------------|
| TV service | Run `python3 tools/server.py` on your PC. It answers the TV's discovery, so the TV also sends its event log (HTTP, port 9000) to the PC — see [tools](../tools/README.md) |
| TV launcher | *Diagnostics* screen |

## Troubleshooting

**The strip stays dark.**
- Check *Outputs* on the TV: the WLED controller should be listed as connected. Pick a *Static color* on Home to test the wiring.
- Check WLED's *LED Preferences* (GPIO, length), that the ESP32 GND and the strip GND are connected, and that DATA goes through the 330 Ω resistor.

**Colors are wrong (e.g. red shows as blue).** WS2811 strips differ in channel order. Change *Color order* in WLED's *LED Preferences* until a red static color shows red.

**Sides are mirrored or shifted.** Re-check the start corner and direction in *Strip layout*: the white LED must be the physical first LED.

**The TV doesn't find WLED.**
- TV and WLED must be in the same subnet (no guest network, no client isolation).
- Enter WLED's IP on *Outputs* to skip the search, or press *Search now*.

**The strip doesn't react to the picture on some models.** The hardware color-measurement block is missing on some processors (e.g. Q6F, [#2](https://github.com/exzos28/tizen-os-ambilight/issues/2)). The TV service log shows `CaptureError invalid HW condition`. Please report your model — see [CONTRIBUTING.md](CONTRIBUTING.md).
