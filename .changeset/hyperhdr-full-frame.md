---
"tizen-os-ambilight": minor
---

HyperHDR: an experimental *Full picture* switch in Outputs (`hyperhdr.fullFrame`). HyperHDR then gets the video itself, downsampled to 160×90, instead of the image made from the 14 edge samples, whenever the TV's video capture has a picture; menus and protected video fall back to the edges ([#74](https://github.com/exzos28/tizen-os-ambilight/issues/74)). The video capture also got the guard bands and crash guard of the screen capture.
