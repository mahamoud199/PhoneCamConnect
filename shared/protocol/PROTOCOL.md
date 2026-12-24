# PhoneCam Connect Protocol v2 (Backward-Compatible with v1)

## Transports
| Channel | Transport | Port | Purpose |
|---|---|---|---|
| Discovery | UDP broadcast/unicast | 47810 | Find phones on LAN |
| Control | TCP, newline-delimited JSON (UTF-8) | 47811 | Pairing + control + telemetry + network info |
| Video | TCP, binary framed H.264 Annex B | 47812 | Video stream (requires active paired control IP) |
| OBS Relay | UDP unicast loopback | 47813 | Local H.264 feed for OBS Media Source (SPS/PPS repeated on IDR) |
| Bluetooth | RFCOMM (SPP UUID `00001101-0000-1000-8000-00805F9B34FB`, SDP name `PhoneCamConnect`) | - | Authenticated discovery/pairing/bootstrap/control ONLY (never video) |
| USB | Same TCP protocol via `adb forward tcp:47811 tcp:47811` + `tcp:47812`, or USB tethering IP | 47811/47812 | Low-latency video |

Wi-Fi is the default video transport. USB uses the identical protocol (lowest latency).
Bluetooth uses the **same authenticated JSON control protocol** as TCP 47811, plus
`hello`/`hello_ack` device identification and `get_network_info`/`network_info` bootstrap
so Windows can automatically discover the phone's Wi-Fi / USB-tether / hotspot IP even
when UDP 47810 is blocked by a router firewall or AP isolation.
No internet server is involved; everything stays on the local network / cable.

## Discovery
Windows broadcasts to 255.255.255.255:47810 (and per-subnet broadcast addresses):
`{"type":"discover","version":2,"client":"PhoneCam Connect Windows","clientId":"<guid>"}`
Phone replies unicast:
`{"type":"device_announce","version":2,"deviceId":"<stable id>","deviceName":"...","model":"...","controlPort":47811,"videoPort":47812,"transports":["wifi","usb","bluetooth"],"battery":82}`

## Control messages (JSON, one per line — identical over TCP 47811 & Bluetooth RFCOMM)
Client -> Phone:
- `{"type":"hello","version":2,"client":"PhoneCam Connect Windows","clientId":"...","clientName":"DESKTOP-..."}`
  Identifies a PhoneCam Connect peer (used by Windows over Bluetooth RFCOMM to filter out non-PhoneCam SPP devices).
- `{"type":"pair_request","clientId":"...","clientName":"DESKTOP-...","pairingToken":null,"pairingCode":"482910"}`
  `pairingCode` is an optional 6-digit visual confirmation code shown on both
  PC and phone during first-time approval (backward-compatible if omitted).
  Phone stores trusted PCs **per `clientId`** (multi-PC support) and validates tokens in
  constant time (`MessageDigest.isEqual`). Approval prompt times out after 60 seconds.
- `{"type":"get_network_info"}` (paired only)
  Returns categorized IPv4 addresses (`wifi`, `usb_tether`, `hotspot`, `other`) so a
  Bluetooth-paired PC can immediately bootstrap TCP 47811/47812 video without UDP broadcast.
- `{"type":"status"}` (paired only)
  Requests an immediate `device_status` snapshot.
- `{"type":"camera_config","camera":"back|front","width":1280,"height":720,"fps":30,"bitrateKbps":4000,"flash":false}`
  If only `bitrateKbps` changes while streaming, the phone updates MediaCodec live
  via `PARAMETER_KEY_VIDEO_BITRATE` without tearing down the encoder.
- `{"type":"camera_control","zoom":1.5,"exposureEv":0,"wbMode":"auto","afMode":"auto","triggerFocus":false}`
  All fields are optional; phone clamps values to hardware capabilities and echoes
  applied values inside `device_status`. Supported `wbMode`:
  `auto | daylight | cloudy | tungsten | fluorescent`.
  Supported `afMode`: `auto | locked`.
- `{"type":"request_keyframe"}` (paired only)
  Asks the phone encoder to emit an immediate SPS/PPS + IDR keyframe (used after
  reconnect, OBS late-join, or stall recovery).
- `{"type":"stream_start"}` (paired only)
- `{"type":"stream_stop"}` (paired only)
- `{"type":"ping","ts":123456}`

Phone -> Client:
- `{"type":"hello_ack","version":2,"deviceId":"...","deviceName":"...","model":"...","controlPort":47811,"videoPort":47812,"transports":["wifi","usb","bluetooth"],"requiresPairing":true,"supportsCameraControl":true,"supportsNetworkInfo":true,"battery":82}`
- `{"type":"pair_result","approved":true,"pairingToken":"...","deviceId":"...","deviceName":"..."}`
- `{"type":"network_info","controlPort":47811,"videoPort":47812,"hotspotActive":false,"bestIp":"192.168.1.42","addresses":[{"ip":"192.168.1.42","kind":"wifi","iface":"wlan0","priority":100}]}`
- `{"type":"device_status","streaming":true,"camera":"back","width":1280,"height":720,"fps":30,"bitrateKbps":4000,"flash":false,"hasFlash":true,"zoom":1.0,"minZoom":1.0,"maxZoom":8.0,"exposureEv":0,"minExposureEv":-6,"maxExposureEv":6,"wbMode":"auto","afMode":"auto","battery":82,"temperatureC":36.5,"thermalWarning":false,"droppedFrames":0,"rotationDeg":0,"bestIp":"192.168.1.42"}`
- `{"type":"error","code":"camera_busy","message":"..."}`
- `{"type":"pong","ts":123456}`

## Bluetooth Smart Bootstrap Flow
1. Windows connects to paired phone RFCOMM SPP service (`PhoneCamConnect`).
2. Windows sends `hello`; phone responds `hello_ack` confirming identity.
3. Windows sends `pair_request` (cached token or 6-digit visual confirmation); phone approves once and returns `pairingToken` (or rejects & closes).
4. Windows sends `get_network_info`; phone replies with prioritized `addresses` (`usb_tether` > `hotspot` > `wifi` > `other`).
5. Windows silently connects TCP `47811` using the same `pairingToken` (no second dialog!), connects TCP `47812` (passes paired-IP gate), and starts streaming.
6. If TCP `47811` drops mid-stream, Bluetooth stays connected as an out-of-band control channel to stop, send `request_keyframe`, receive live telemetry, fetch updated IPs, and auto-reconnect.

## Shared-memory frame handoff (Windows WPF -> DirectShow filter)
Named mapping: `PhoneCamConnectFrame`, size `16 + 1920 * 1080 * 4` bytes.
Header (16 bytes, little-endian `int32`):
- offset 0: `width` (0 when inactive / stopped / privacy-paused)
- offset 4: `height` (0 when inactive / stopped / privacy-paused)
- offset 8: `sequence` (seqlock: odd while writing pixels, even when frame is complete)
- offset 12: `heartbeatMs` (low 32 bits of `Environment.TickCount64` / `GetTickCount64`)
Followed by `width * height * 4` bytes of top-down BGRA32 pixel data.

## Video framing (TCP 47812)
Each frame: 24-byte header, little-endian:
- bytes 0-3: magic `PCC1`
- byte 4: frame type (1 = H.264 access unit, 2 = codec config SPS/PPS)
- byte 5: flags (bit0 = keyframe)
- bytes 6-7: reserved (0)
- bytes 8-15: presentation timestamp, microseconds (int64)
- bytes 16-19: payload length (uint32)
- bytes 20-23: sequence number (uint32)
Payload: H.264 Annex B NAL units (start codes included). SPS/PPS are sent as a
type-2 frame before the first keyframe and after every config change.

## Security / privacy
- Pairing always requires on-phone approval the first time (token afterwards).
- TCP 47812 video connections are restricted to remote IPs that hold an actively
  paired control session on TCP 47811 (works identically over Wi-Fi and `adb forward`).
- No cloud, no account, no mandatory video storage anywhere in the pipeline.
- Local MP4 recording and PNG snapshots run strictly on the user's PC only when clicked.
- The phone shows a persistent streaming indicator and a Stop button.
- Tokens are random 32-byte values, revocable from the phone settings.

## Future: WebRTC
v2 may replace raw TCP with WebRTC (lower latency + congestion control) using the
same control channel for signaling. Not in MVP.
