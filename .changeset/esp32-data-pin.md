---
"tizen-os-ambilight": minor
---

ESP32: the strip's data pin can be changed in the web app (*Device* → *LED strip* → *Data pin*), so ready-made ESP32 boards such as WLED controllers work without rebuilding the firmware (#59). GPIO 23 stays the default; the new pin applies after the restart.
