---
"tizen-os-ambilight": patch
---

TV app: the remote works on Tizen 5.5 (Chromium 69). The UI rendered once and then froze, because Preact schedules re-renders with `queueMicrotask` (Chromium 71+); the app now adds it, and `Promise.allSettled` (Chromium 76+), when the web engine lacks them (#37). The strip preview on Layout keeps its 16:9 shape on engines without `aspect-ratio` (Tizen 5.5–6.0).
