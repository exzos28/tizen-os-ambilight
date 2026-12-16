---
"tizen-os-ambilight": minor
---

TV service: the captures run side by side (#64). The hardware capture stays first; on a TV without it, or when it has no picture for 10 s (not ready as in #60 / #67), the video-plane capture joins and the colors come from whichever has a picture, switching back once the hardware capture works again. TVs whose hardware capture works don't load the video plane. Diagnostics lists each capture, and the service logs its memory and CPU every 30 s.
