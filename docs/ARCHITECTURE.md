# Architecture

```
Android phone                                   Windows 10 laptop
+-----------------------------+   UDP 47810     +------------------------------+
| CameraX preview + analysis  | <-------------- | DiscoveryService             |
| MediaCodec H.264 encoder    |   TCP 47811     | ControlClient (JSON)         |
| ControlServer (pairing UI)  | <-------------- | VideoReceiver (framed H264)  |
| VideoServer (framed H264)   |   TCP 47812     | FFmpeg decode -> BGRA frames |
| Bluetooth RFCOMM control    | <~~ BT control  | Preview + stats + SQLite     |
+-----------------------------+                 | Shared-memory frame ring     |
        USB: adb forward / tethering            +---------------+--------------+
        (same TCP ports)                                        |
                                          +---------------------+------------------+
                                          | DirectShow filter "PhoneCam Connect"   |
                                          | (Zoom/Meet/Teams/OBS/Discord pick it)  |
                                          | OBS path: UDP relay -> OBS Media Src   |
                                          | -> OBS Virtual Camera (MVP fallback)   |
                                          +----------------------------------------+
```

## Decisions
- Phone is the server (control + video); PC connects after discovery/pairing.
- H.264 over raw TCP on LAN: simple, works over Wi-Fi and USB identically.
- Bluetooth never carries video (bandwidth); discovery/pairing/control only.
- Virtual camera MVP: DirectShow source filter fed by shared memory. A DirectShow
  filter is a COM DLL - it needs admin registration (regsvr32), NOT kernel-driver
  signing. A future AVStream/Media Foundation driver WOULD need Microsoft signing
  (EV certificate + attestation/HLK) - documented honestly, not attempted here.
- OBS fallback: relay to OBS as Media Source, then OBS Virtual Camera.
