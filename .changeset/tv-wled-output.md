---
"tizen-os-ambilight": minor
---

TV: drive a WLED controller instead of this project's ESP32 firmware. The TV service now keeps the LED layout, brightness, mode, color and style itself, runs the color pipeline (smoothing, saturation, scene cuts, white balance, gamma) and streams finished LED colors to WLED over DDP. WLED is found on the network automatically, or at an address typed in Outputs. The launcher screens work as before; the ESP32 firmware and its phone web app are removed from the repository (flash WLED instead).
