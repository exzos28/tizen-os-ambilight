# tizen-os-ambilight

## 1.6.0

### Minor Changes

- [#75](https://github.com/exzos28/tizen-os-ambilight/pull/75) [`a55604c`](https://github.com/exzos28/tizen-os-ambilight/commit/a55604c567eb11ccb96a6b0b63da27e9986f0213) Thanks [@exzos28](https://github.com/exzos28)! - HyperHDR: an experimental *Full picture* switch in Outputs (`hyperhdr.fullFrame`). HyperHDR then gets the video itself, downsampled to 160×90, instead of the image made from the 14 edge samples, whenever the TV's video capture has a picture; menus and protected video fall back to the edges ([#74](https://github.com/exzos28/tizen-os-ambilight/issues/74)). The video capture also got the guard bands and crash guard of the screen capture.

### Patch Changes

- [#76](https://github.com/exzos28/tizen-os-ambilight/pull/76) [`7cf4d64`](https://github.com/exzos28/tizen-os-ambilight/commit/7cf4d64c60c06c0a2346616bb66d4c709b3c8b4d) Thanks [@exzos28](https://github.com/exzos28)! - HyperHDR: a comma or the Arabic comma "،" that the TV keyboard types in place of the dot in the host is now read as a dot, so `192،168.50.184` connects instead of retrying forever with "Name or service not known". A host with a character that can't be in an address (a space, "/") is refused with an error that names it.

## 1.5.1

### Patch Changes

- [#72](https://github.com/exzos28/tizen-os-ambilight/pull/72) [`37e5cb8`](https://github.com/exzos28/tizen-os-ambilight/commit/37e5cb842cbc0d2857d19aad84ac57971a052d70) Thanks [@exzos28](https://github.com/exzos28)! - TV app: its own icon on the TV's home screen (the rainbow-framed screen, 512 × 512) instead of Tizen's default one.

- [#71](https://github.com/exzos28/tizen-os-ambilight/pull/71) [`3773e5f`](https://github.com/exzos28/tizen-os-ambilight/commit/3773e5fc8e0bfedcd50faee81a0b29f8a7de47fc) Thanks [@AirAlarm](https://github.com/AirAlarm)! - TV app: the *Sides* and *Grey ramp* test patterns fill the top and bottom edge bands to the sample points again. Since the top and bottom samples moved to 330 px ([#31](https://github.com/exzos28/tizen-os-ambilight/issues/31)) they sat 165–173 px in on the 1920×1080 stage while the bands stayed 160 px deep, so those samples measured the black middle and the top and bottom of the strip stayed dark in both patterns.

## 1.5.0

### Minor Changes

- [#65](https://github.com/exzos28/tizen-os-ambilight/pull/65) [`08f9b25`](https://github.com/exzos28/tizen-os-ambilight/commit/08f9b2578c64205fc2c61fbb83419f887e1aaa3e) Thanks [@exzos28](https://github.com/exzos28)! - ESP32: the strip's data pin can be changed in the web app (*Device* → *LED strip* → *Data pin*), so ready-made ESP32 boards such as WLED controllers work without rebuilding the firmware ([#59](https://github.com/exzos28/tizen-os-ambilight/issues/59)). GPIO 23 stays the default; the new pin applies after the restart.

- [#69](https://github.com/exzos28/tizen-os-ambilight/pull/69) [`8021914`](https://github.com/exzos28/tizen-os-ambilight/commit/802191418c78373dfaec65b2fe5f8d637f5b3db3) Thanks [@exzos28](https://github.com/exzos28)! - TV service: the captures run side by side ([#64](https://github.com/exzos28/tizen-os-ambilight/issues/64)). The hardware capture stays first; on a TV without it, or when it has no picture for 10 s (not ready as in [#60](https://github.com/exzos28/tizen-os-ambilight/issues/60) / [#67](https://github.com/exzos28/tizen-os-ambilight/issues/67)), the video-plane capture joins and the colors come from whichever has a picture, switching back once the hardware capture works again. TVs whose hardware capture works don't load the video plane. Diagnostics lists each capture, and the service logs its memory and CPU every 30 s. With the video plane, Diagnostics shows its real frame rate (~12 fps, not the 125 of a single call) and says that this screen and the test patterns stay dark. A third, older software capture of the screen (from [#55](https://github.com/exzos28/tizen-os-ambilight/issues/55), tested on an AU9000) runs only on a TV with neither the hardware capture nor the video plane, behind guards that keep it off if it misbehaves.

- [#53](https://github.com/exzos28/tizen-os-ambilight/pull/53) [`7d9642e`](https://github.com/exzos28/tizen-os-ambilight/commit/7d9642ec5d69ae2bfbf1d2de57e4648ad6b53aae) Thanks [@exzos28](https://github.com/exzos28)! - TV service: experimental video-plane capture for TVs without the hardware one (Home said *This TV does not expose the capture API*, e.g. [#45](https://github.com/exzos28/tizen-os-ambilight/issues/45)). It reads the picture through Samsung's software capture, the same 14 spots as before; protected video and menus leave the strip dark. It needs a Partner certificate. TVs whose hardware capture works are not affected.

## 1.4.2

### Patch Changes

- [#50](https://github.com/exzos28/tizen-os-ambilight/pull/50) [`58ff040`](https://github.com/exzos28/tizen-os-ambilight/commit/58ff04035ea6fd8fd91e8033f13ac90b93ebc952) Thanks [@exzos28](https://github.com/exzos28)! - TV app: the remote works on Tizen 5.5 (Chromium 69). The UI rendered once and then froze, because Preact schedules re-renders with `queueMicrotask` (Chromium 71+); the app now adds it, and `Promise.allSettled` (Chromium 76+), when the web engine lacks them ([#37](https://github.com/exzos28/tizen-os-ambilight/issues/37)). The strip preview on Layout keeps its 16:9 shape on engines without `aspect-ratio` (Tizen 5.5–6.0).

## 1.4.1

### Patch Changes

- [`78f436c`](https://github.com/exzos28/tizen-os-ambilight/commit/78f436c2500a2c7166607ce5c394c24d325e9508) Thanks [@exzos28](https://github.com/exzos28)! - TV app: built for Chromium 69 (Tizen 5.5, 2020 TVs) instead of Chromium 94, so it starts on Tizen 5.5 and 6.0 TVs, where it stopped with "Unexpected token =" ([#37](https://github.com/exzos28/tizen-os-ambilight/issues/37), [#47](https://github.com/exzos28/tizen-os-ambilight/issues/47)). Older engines may still space some elements differently.

## 1.4.0

### Minor Changes

- [#41](https://github.com/exzos28/tizen-os-ambilight/pull/41) [`3f68070`](https://github.com/exzos28/tizen-os-ambilight/commit/3f6807046716b40c0a7289f7cbb2042cd3519ee0) Thanks [@exzos28](https://github.com/exzos28)! - TV app: the capture delay can be changed on Diagnostics (*Capture timing*, 20–100 ms, saved on the TV), for TVs where single LEDs jump on a still picture. An S90C now defaults to 35 ms ([#33](https://github.com/exzos28/tizen-os-ambilight/issues/33)), other TVs stay at 20 ms. The ESP32 doesn't need an update.

## 1.3.1

### Patch Changes

- [#39](https://github.com/exzos28/tizen-os-ambilight/pull/39) [`4ce3195`](https://github.com/exzos28/tizen-os-ambilight/commit/4ce31957788160533449a4eb09cb283dd2c5cc33) Thanks [@exzos28](https://github.com/exzos28)! - TV app: when the launcher doesn't start or crashes, it shows the error with its stack, the app version and the web engine on screen instead of a black screen, for a photo in a TV report.

## 1.3.0

### Minor Changes

- [#17](https://github.com/exzos28/tizen-os-ambilight/pull/17) [`6d81a15`](https://github.com/exzos28/tizen-os-ambilight/commit/6d81a1549adec7602d927ef8a4c9227fc972ac73) Thanks [@exzos28](https://github.com/exzos28)! - ESP32: colors fade in RGB with adaptive smoothing (new `smoothing_ms` setting), and saturation is boosted around luma so brightness stays the same. The protocol package adds shared response presets: Movies, Everyday, Music, Games.

- [#28](https://github.com/exzos28/tizen-os-ambilight/pull/28) [`35ecbeb`](https://github.com/exzos28/tizen-os-ambilight/commit/35ecbeb043342ae5a51515f039d84930caba1ca5) Thanks [@exzos28](https://github.com/exzos28)! - TV app: Home has a Style card with four presets (Movies, Everyday, Music, Games) and shows the status of capture and the outputs in the header. The live preview and the test pattern moved to Diagnostics.

### Patch Changes

- [#29](https://github.com/exzos28/tizen-os-ambilight/pull/29) [`c283501`](https://github.com/exzos28/tizen-os-ambilight/commit/c283501892822b9377d4e4f0db5bf037b18c47f7) Thanks [@exzos28](https://github.com/exzos28)! - ESP32: flashes, subtitles and credits no longer strobe the strip (a large step up is softened, scene cuts stay crisp), fades stay smooth, dark scenes stay lit longer, and the strip fades in and out instead of popping when frames start or stop. The Music and Games styles are calmer: 120 ms / saturation 1.1 and 80 ms / 1.15.

- [#22](https://github.com/exzos28/tizen-os-ambilight/pull/22) [`ca4d119`](https://github.com/exzos28/tizen-os-ambilight/commit/ca4d119e9a161118f98ff320fc95397154d88104) Thanks [@AirAlarm](https://github.com/AirAlarm)! - ESP32: the station link is supervised again after a Wi-Fi dropout. The board now re-begins the saved network every 60 s and restarts itself if it stays down for 90 s, instead of sitting silent with the strip blanked until it is power-cycled. `GET /metrics` also reports `reset_reason` and `wifi_status`, so a report can say why the board restarted.

- [#31](https://github.com/exzos28/tizen-os-ambilight/pull/31) [`de9312d`](https://github.com/exzos28/tizen-os-ambilight/commit/de9312dc4d15cc72d51c266511abade537bbd4ec) Thanks [@exzos28](https://github.com/exzos28)! - TV service: the top and bottom sample points sit deeper (330 px instead of 250 px on a 4K picture), so on 2.39:1 films they measure the picture instead of the black bars and the top and bottom of the strip light up.

- [#18](https://github.com/exzos28/tizen-os-ambilight/pull/18) [`c9ff521`](https://github.com/exzos28/tizen-os-ambilight/commit/c9ff521384ae5cb8167e2851b665075d8f8f4189) Thanks [@exzos28](https://github.com/exzos28)! - TV service: built for Tizen 5.5 and newer, so it also starts on 2020–2023 TVs (it needed Tizen 8.0 before), and capture tries the older `cs_ve_*` functions of the video processor.

## 1.2.1

### Patch Changes

- [#11](https://github.com/exzos28/tizen-os-ambilight/pull/11) [`d64bb90`](https://github.com/exzos28/tizen-os-ambilight/commit/d64bb90a83d47798e96bc058419ef234a9a35535) Thanks [@exzos28](https://github.com/exzos28)! - TV app: Back in a section returns to the menu on the left instead of Home, and ▲ ▼ on the menu switch sections without pressing OK.
  Picture: a slider changes only after OK; OK or Back again ends editing, so ◀ ▶ move between the controls.

## 1.2.0

### Minor Changes

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`a75ee1d`](https://github.com/exzos28/tizen-os-ambilight/commit/a75ee1d8d202ce643cca9980e68ccede06335846) Thanks [@exzos28](https://github.com/exzos28)! - The ESP32 controller can now switch the lighting off and on without losing its settings, blink the strip white to show which controller you are talking to, and restart on request. Its HTTP API also reports how many frames arrived from the TV and how long ago the last one came, and it can be called from other web pages on your network.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`58c5e22`](https://github.com/exzos28/tizen-os-ambilight/commit/58c5e2207c40b07f5fb2667c4790d4f1a89783fa) Thanks [@exzos28](https://github.com/exzos28)! - The controller's web page is redesigned for phones and now looks like the TV app: Home has the lighting switch, brightness, mode and static colors with the live status below, and Picture, Layout and Device have the rest. A new controller opens straight on a Wi-Fi setup screen that also tells you how to find it afterwards.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`038d682`](https://github.com/exzos28/tizen-os-ambilight/commit/038d682529086fd8bc332b1429030a82b1dd4ef6) Thanks [@exzos28](https://github.com/exzos28)! - The controller's web page now has a lighting on/off switch, a button that blinks the strip to show which controller you are on, and a Restart button, and its Status tab shows how many frames arrived from the TV and how long ago the last one came.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`faf7f84`](https://github.com/exzos28/tizen-os-ambilight/commit/faf7f8420b9f14064922f8a3065afb389499de58) Thanks [@exzos28](https://github.com/exzos28)! - The TV app has a new Home screen: turn the lighting on and off, set the brightness and switch between following the picture and a static color right from the remote, with a live preview and the status of capture and every LED controller. When something is wrong, a banner on top says what and offers the fix, such as starting the service or searching for the controller again.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`7f39189`](https://github.com/exzos28/tizen-os-ambilight/commit/7f39189f03b854e03e562e55fb54d58358ba49df) Thanks [@exzos28](https://github.com/exzos28)! - The TV app now has an Outputs screen and a first-run setup that turn the LED controllers and a HyperHDR server on or off and set HyperHDR's address right on the TV, with no rebuild or reinstall.

- [#7](https://github.com/exzos28/tizen-os-ambilight/pull/7) [`987df1a`](https://github.com/exzos28/tizen-os-ambilight/commit/987df1a085d4ca8a8ff146daa95a48951e331822) Thanks [@exzos28](https://github.com/exzos28)! - Every release now includes the TV package (`ambilight-tv-vX.Y.Z.wgt`, launcher and service in one file), so the TV apps can be installed with [Apps2Samsung](https://github.com/Apps2Samsung/Apps2Samsung) without building them. It is signed with the Tizen SDK's default certificate and has to be re-signed for your TV, which Apps2Samsung does. The TV apps now carry the project version, shown in the launcher next to its title — please include it in bug reports.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`2db21d2`](https://github.com/exzos28/tizen-os-ambilight/commit/2db21d268ed5c1036c887eb9a0d0908bc48c1d53) Thanks [@exzos28](https://github.com/exzos28)! - The TV service can now turn its ESP32 and HyperHDR outputs on or off and change the HyperHDR target while it runs, keeping the choice on the TV instead of needing a rebuild.

- [#7](https://github.com/exzos28/tizen-os-ambilight/pull/7) [`05cd0b5`](https://github.com/exzos28/tizen-os-ambilight/commit/05cd0b5846b4f892a6fa95e8e00e9c03f882b2b9) Thanks [@exzos28](https://github.com/exzos28)! - The TV launcher now shows whether your TV is supported: a status panel reports whether screen capture works (with the hardware parameters and fps, or the reason it doesn't), whether frames are being sent to the ESP32 controllers and HyperHDR, and a live preview of the captured colors. No PC with `tools/server.py` is needed to check a TV anymore.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`3aff9d8`](https://github.com/exzos28/tizen-os-ambilight/commit/3aff9d8049c05c4b22f998fef20cb2ff167aba74) Thanks [@exzos28](https://github.com/exzos28)! - The TV launcher's test pattern is now a set of patterns switched with ◀ ▶ — color wheel, solid colors, sides in the calibration preview colors, quadrants, a chase around the edge, a grey ramp, a hue sweep and a flicker torture test — to check the strip, its mapping and its calibration.

### Patch Changes

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`6e475ac`](https://github.com/exzos28/tizen-os-ambilight/commit/6e475ac6224314b6f504a9af87f494a1ca542130) Thanks [@exzos28](https://github.com/exzos28)! - The strip picks up the picture sooner after the TV is switched on: the service retries capture after 1, 2 and 3 s instead of 5 and 10 s.

- [#10](https://github.com/exzos28/tizen-os-ambilight/pull/10) [`836c9ec`](https://github.com/exzos28/tizen-os-ambilight/commit/836c9ecbd8f7bf954205ec9dd9090f207bf8c193) Thanks [@exzos28](https://github.com/exzos28)! - The TV service uses less memory while it runs in the background.

## 1.1.0

### Minor Changes

- [`5f4d94d`](https://github.com/exzos28/tizen-os-ambilight/commit/5f4d94de00cc68e3767cf427e3fe3b0b5a9b5c1c) Thanks [@exzos28](https://github.com/exzos28)! - The ESP32 firmware now reports its version: on the web UI's *Status* tab, in `GET /status` (`version`) and in the boot log. Please include it in bug reports.

## 1.0.0

First tagged release — see the [v1.0.0 release notes](https://github.com/exzos28/tizen-os-ambilight/releases/tag/v1.0.0).
