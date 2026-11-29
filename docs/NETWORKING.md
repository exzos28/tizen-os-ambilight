# Networking

Single reference for every port, packet format and endpoint used by the project.

The machine-readable definition lives in [`protocol/`](../protocol/README.md): JSON Schemas for
every HTTP body and MessagePort message (with ranges, defaults and units), `constants.json` for
ports, discovery and frame layout, and example messages. TypeScript types and clients
(`packages/protocol`) are generated
from it. The tables below are the human-readable summary; if they disagree, `protocol/` wins.

```mermaid
sequenceDiagram
    participant UI as TV (UI)<br/>Tizen Web App
    participant SVC as TV (Service)<br/>.NET ServiceApplication
    participant ESP as WLED<br/>controller
    participant PC as PC (optional)<br/>tools/server.py

    Note over UI,SVC: Service lifecycle

    UI->>SVC: launchAppControl (command=start)
    UI->>SVC: launchAppControl (command=stop)

    Note over SVC,PC: Discovery — UDP broadcast, at service start and on Start

    SVC->>ESP: HTTP GET /json/info (subnet scan or the set address)
    SVC->>PC: UDP broadcast :9003 "AMBILIGHT_DISCOVER"
    PC-->>SVC: "AMBILIGHT_DISCOVER:<pc_ip>"

    Note over SVC,PC: Streaming — to every host that replied

    loop every ~140 ms
        SVC->>SVC: libvideoenhance.so — measure 14 edge points
        SVC->>ESP: DDP UDP :4048 LED colors
        SVC->>PC: UDP :9001 frame
    end

    Note over SVC,PC: Event log — HTTP, fire-and-forget

    SVC->>PC: HTTP POST :9000 {"event": "...", ...}
```

## Ports

| Port | Protocol | Listener | Sender | Purpose |
|------|----------|----------|--------|---------|
| 9000 | HTTP | `tools/server.py` | TV service | Event log (JSON POST) |
| 9001 | UDP | `tools/server.py` | TV service, `tools/led_tester.py` | [Color frames](#color-frame-udp-9001) |
| 9003 | UDP | `tools/server.py` | TV service (broadcast) | [Discovery](#discovery-udp-9003) |
| 80 | HTTP | WLED | TV service | `/json/info`, `/json/state` (on/off) |
| 4048 | UDP | WLED | TV service | DDP LED colors |
| 19400 | TCP | HyperHDR | TV service (optional) | [HyperHDR FlatBuffers input](#hyperhdr-tcp-19400) — off by default |

## Discovery (UDP 9003)

1. The TV service broadcasts the ASCII string `AMBILIGHT_DISCOVER` to `255.255.255.255:9003`.
2. Every listener replies by unicast to the sender's address and port: `AMBILIGHT_DISCOVER:<own-ip>`.
3. The service collects replies for 2 s. If at least one arrived, it streams to **all** of them. Otherwise it retries — 30 quick attempts (~1 min), then one every 10 s — until a host answers.

Discovery runs in the background and never delays capture. Once hosts are known, the service re-probes every 30 s, so new controllers and IP changes are picked up while streaming; a host that hasn't replied for 2 minutes is dropped. *Search now* in the TV launcher (shown while no controller answers) probes immediately.

## Color frame (UDP 9001)

One datagram per frame, no header or checksum:

```
offset  size          field
0       1             hCount — samples per horizontal edge (top, bottom)
1       1             vCount — samples per vertical edge (left, right)
2       hCount × 3    top     R,G,B …   left → right
        vCount × 3    right   R,G,B …   top → bottom
        hCount × 3    bottom  R,G,B …   right → left
        vCount × 3    left    R,G,B …   bottom → top
```

The samples go clockwise around the screen starting at the top-left corner. Channels are 8-bit (the hardware returns 10-bit values; the service shifts them right by 2).

With the current TV settings (`hCount = 4`, `vCount = 3`) a frame is `2 + 14 × 3 = 44` bytes.

The TV sends WLED colors as DDP (UDP 4048) instead; this format is what `tools/server.py` and `tools/led_tester.py` use.

## HyperHDR (TCP 19400)

Optional output, configured in `tv/service/res/ambilight.json` — setup in [HYPERHDR.md](HYPERHDR.md). The service speaks HyperHDR's FlatBuffers protocol (`hyperhdr_request.fbs`, v20+):

1. Each message is a FlatBuffers `Request`, prefixed with its length as a 4-byte **big-endian** integer.
2. After connecting: `Register { origin: "Tizen Ambilight", priority }` (50–250).
3. Per frame: `Image { RawImage { data, width, height } }` — an RGB image (default 64 × 36) rendered from the edge samples, `duration` left at −1.
4. HyperHDR answers every message with a `Reply { error, video, registered }`; the service reads them and treats 3 s without an answer as a dead connection.
5. Disconnecting releases the priority; no `Clear` is sent.

## TV service event log (HTTP 9000)

`POST http://<host>:9000/` with a JSON body:

```json
{"event": "Frame", "app": "Service", "timestamp": "2026-10-31T12:00:00.0000000Z", "data": "#201 7fps p0=(12,8,40)"}
```

The service sends events to every discovered host. Only `tools/server.py` listens on this port; requests to ESP32s fail silently.
