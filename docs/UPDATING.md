# Updating the ESP32 firmware

How to put a new firmware on a controller that already works. Your settings (Wi-Fi, strip layout, colors) stay unless you pick a clean install. The first install is in [Installation § ESP32 firmware](INSTALL.md#1-esp32-firmware).

- [1. Pick a way](#1-pick-a-way)
- [2. Before you start](#2-before-you-start)
- [3. Over Wi-Fi](#3-over-wi-fi) (recommended)
- [4. Over USB, settings kept](#4-over-usb-settings-kept)
- [5. Clean install over USB](#5-clean-install-over-usb)
- [6. From source with PlatformIO](#6-from-source-with-platformio)
- [7. Check the result](#7-check-the-result)
- [8. Troubleshooting](#8-troubleshooting)

## 1. Pick a way

| Your situation | Way | Settings | You need |
|---|---|---|---|
| The controller is on your Wi-Fi | [3. Over Wi-Fi](#3-over-wi-fi) | kept | A computer on the same network, Python 3 |
| No Wi-Fi, or the Wi-Fi update fails | [4. Over USB](#4-over-usb-settings-kept) | kept | A USB data cable, Chrome / Edge or esptool |
| A fresh start, or nothing else helps | [5. Clean install](#5-clean-install-over-usb) | **erased** | Same as over USB |
| You build the firmware yourself | [6. PlatformIO](#6-from-source-with-platformio) | kept | PlatformIO, Node.js |

## 2. Before you start

**1. See which version you have.** Any of:

| Where | What to look at |
|---|---|
| Controller web app (`http://ambilight.local`) | *Device* tab → *Firmware* |
| TV app | *Diagnostics* → *Outputs* → *LED controller* → *Firmware* |
| Browser | `http://<controller-ip>/status` → `"version"` |

**2. Download the firmware** from the [latest release](https://github.com/exzos28/tizen-os-ambilight/releases/latest), under *Assets*:

| File | When |
|---|---|
| `ambilight-esp32-app.bin` | Every update (ways 3, 4, 6) |
| `ambilight-esp32-factory.bin` | Clean install only (way 5) |
| `SHA256SUMS.txt` | Optional check: `shasum -a 256 -c SHA256SUMS.txt --ignore-missing` |

The release notes say what changed; lines starting with "ESP32:" are about the firmware.

**3. Note the controller's address and update password.** They are on the *Device* tab → *Updates over Wi-Fi*:

| Setting | Default | Used as |
|---|---|---|
| Name on the network | `ambilight` | The address `ambilight.local` |
| Update password | `123456` | The password of the Wi-Fi update |

If `ambilight.local` doesn't open on your computer, use the controller's IP address instead. It is on the *Device* tab and in your router's list of devices; with the default fixed address it ends in `.245`.

## 3. Over Wi-Fi

The computer sends an invitation to the controller, and the controller then downloads the firmware from the computer. Both must be on the same network, and the computer's firewall must let Python accept that incoming connection.

### macOS and Linux

From a copy of this repository ([download it as a ZIP](https://github.com/exzos28/tizen-os-ambilight/archive/refs/heads/main.zip) or `git clone`):

```sh
esp32/scripts/ota.sh --file ~/Downloads/ambilight-esp32-app.bin --host ambilight.local
```

| Option | Default | When to change it |
|---|---|---|
| `--host` | `ambilight.local` | Another name, or the IP address, e.g. `--host 192.168.1.245` |
| `--auth` | `123456` | You changed the update password |
| `--pr <number>` or `--run <id>` instead of `--file` | — | To test the firmware CI built for a pull request or a workflow run (needs [`gh`](https://cli.github.com/), signed in) |

The script downloads Espressif's `espota.py` once, checks it, and runs the upload. On macOS it uses the system `/usr/bin/python3`, which the firewall usually already lets through.

### Windows

1. Install [Python 3](https://www.python.org/downloads/) (tick *Add python.exe to PATH*).
2. Download [`espota.py`](https://raw.githubusercontent.com/espressif/arduino-esp32/2.0.17/tools/espota.py) into the folder with `ambilight-esp32-app.bin` (right-click → *Save link as*).
3. Open a command prompt in that folder and run (with your address and password):

   ```bat
   python espota.py -i ambilight.local -p 3232 -a 123456 -f ambilight-esp32-app.bin -r
   ```

4. If Windows asks whether Python may use the network, allow it on private networks.

### What you see

```text
Sending invitation to ambilight.local ..
Authenticating...OK
Uploading: [============================================================] 100% Done...
```

Then the controller restarts: the strip goes dark for 10–20 seconds and comes back on its own. Go on with [7. Check the result](#7-check-the-result).

## 4. Over USB, settings kept

Connect the ESP32 to the computer with a USB **data** cable (a charge-only cable shows no port). If the board is behind the TV, it is often easier to take it out for this.

### In the browser (Chrome or Edge, no installs)

1. Open the [ESP Web Flasher](https://espressif.github.io/esptool-js/) and press *Connect*. Pick the ESP32's port (`USB Serial`, `CP210x` or `CH340`).
2. In *Flash Address* enter `0x10000` and choose `ambilight-esp32-app.bin`.
3. Press *Program* and wait until it finishes.
4. Unplug the USB cable and power the controller as usual.

### With esptool

Install it once with `pip install esptool`, then:

```sh
esptool.py --chip esp32 write_flash 0x10000 ambilight-esp32-app.bin
```

esptool finds the port by itself; if it picks the wrong one, add `--port` (`/dev/cu.usbserial-0001` on macOS, `/dev/ttyUSB0` on Linux, `COM3` on Windows).

> **The address matters.** `0x10000` writes only the firmware. The factory image at `0x0` also erases the settings (see the next section).

## 5. Clean install over USB

Use this only for a fresh start: it **erases all settings**, including the Wi-Fi password and the strip layout.

1. Connect the ESP32 over USB as in [4. Over USB](#4-over-usb-settings-kept).
2. Flash `ambilight-esp32-factory.bin` at **`0x0`**: in the ESP Web Flasher set *Flash Address* to `0x0`, or run:

   ```sh
   esptool.py --chip esp32 write_flash 0x0 ambilight-esp32-factory.bin
   ```

3. Set the controller up again: [Connect to Wi-Fi](INSTALL.md#2-connect-to-wi-fi), then [Calibrate the strip](INSTALL.md#3-calibrate-the-strip).

## 6. From source with PlatformIO

Builds the firmware from your copy of the repository and uploads it. Install the web app dependencies once with `npm install` in `esp32/web`, then:

| Upload | Command (in `esp32`) | Settings |
|---|---|---|
| Over Wi-Fi | `pio run -e ota -t upload` | kept |
| Over USB | `pio run -t upload` | kept |

The Wi-Fi upload goes to `ambilight.local` with the password `123456`. If yours differ, change `upload_port` and `--auth` under `[env:ota]` in [`esp32/platformio.ini`](../esp32/platformio.ini).

## 7. Check the result

| Check | Where | Expected |
|---|---|---|
| New version | Web app → *Device* → *Firmware* | The release you flashed |
| Settings kept | Web app → *Layout*, *Home* | Same LEDs per side, brightness and mode as before |
| Frames arrive | Web app → *Home* status, or TV app → *Diagnostics* → *Outputs* | Frames from the TV while a picture is on screen |
| Strip | Behind the TV | Follows the picture |

## 8. Troubleshooting

### Over Wi-Fi

| Message or symptom | Cause | Fix |
|---|---|---|
| `Host ambilight.local Not Found` | The computer can't resolve the name (mDNS) | Use the IP address: `--host 192.168.1.245` (or `-i` on Windows) |
| `No response from the ESP` | The controller isn't at that address or is off the network | Open `http://<address>/status` in a browser: no answer means a wrong address or the controller is offline |
| `Authenticating...FAIL`, `Authentication Failed` | Wrong update password | Use the one from *Device* → *Updates over Wi-Fi* with `--auth` / `-a`. Forgot it? Set a new one there |
| `Waiting for device...` then `No response from device` | The controller couldn't download the firmware | See [No response from device](#no-response-from-device) |

#### No response from device

It has two causes, and the controller's log tells them apart. Open the log in a second terminal with `nc <controller-ip> 2323` (on Windows: PuTTY, *Raw* connection, port 2323), then start the upload again.

| Log line | Cause | Fix |
|---|---|---|
| `[OTA] Error 2` | The firewall blocked the controller's connection back to the computer | Allow incoming connections for Python, or update [over USB](#4-over-usb-settings-kept) |
| `[OTA] Error 1` | The firmware doesn't fit: the controller was flashed before v1.0.0, with smaller app slots | Flash once [over USB with PlatformIO](#6-from-source-with-platformio) (keeps settings) or do a [clean install](#5-clean-install-over-usb) |

### Over USB

| Message or symptom | Cause | Fix |
|---|---|---|
| No port to pick, or `No serial data received` | A charge-only cable or no driver | Try another cable; install the [CP210x](https://www.silabs.com/developer-tools/usb-to-uart-bridge-vcp-drivers) or [CH340](https://www.wch-ic.com/downloads/CH341SER_EXE.html) driver, whichever chip is on the board |
| `Failed to connect to ESP32: Wrong boot mode detected` | The board didn't enter flashing mode | Hold the **BOOT** button while it connects, release when writing starts |

### After the update

| Symptom | Fix |
|---|---|
| The strip stays dark | Check *Home* → *Lighting* and the mode. Check *Device* → *LED strip* → *Data pin* (GPIO 23 unless your board needs another) |
| The controller doesn't come back after a minute | Power it off and on. If it opens the `ambilight-setup` Wi-Fi network instead, connect it to your Wi-Fi again ([Installation § 2](INSTALL.md#2-connect-to-wi-fi)) |
| The settings are gone | The factory image was flashed at `0x0`. Set it up again ([Installation § 2–3](INSTALL.md#2-connect-to-wi-fi)) |
| Still broken | A [clean install](#5-clean-install-over-usb), then [open an issue](https://github.com/exzos28/tizen-os-ambilight/issues) with the version and what you see |
