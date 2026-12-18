---
"tizen-os-ambilight": minor
---

TV service: the captures run side by side (#64). The hardware capture stays first; on a TV without it, or when it has no picture for 10 s (not ready as in #60 / #67), the video-plane capture joins and the colors come from whichever has a picture, switching back once the hardware capture works again. TVs whose hardware capture works don't load the video plane. Diagnostics lists each capture, and the service logs its memory and CPU every 30 s. With the video plane, Diagnostics shows its real frame rate (~12 fps, not the 125 of a single call) and says that this screen and the test patterns stay dark. A third, older software capture of the screen (from #55, tested on an AU9000) runs only on a TV with neither the hardware capture nor the video plane, behind guards that keep it off if it misbehaves.
