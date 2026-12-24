# PhoneCam Connect — UI design

Source design: Google Stitch project "PhoneCam Connect UI"
https://stitch.google.com/projects/1325431803291842920 (created 22 Dec 2026)

## Visual language
- Near-black background (#0B0F12), dark rounded cards (#151D22 / #1E2A31)
- Teal/cyan accent (#2DD4BF) for selected items and primary actions
- Red (#E5484D) only for the LIVE badge and Stop Streaming
- Large camera preview, pill overlays, one big primary button

## Screens in the design
1. Main Streaming — preview, LIVE badge + timer, resolution/FPS overlay,
   front/back switch, quality chips (Low/Standard/High/Smooth),
   Wi-Fi/USB/Bluetooth status, connected-laptop card, Stop Streaming.
2. Pairing Approval — laptop name, large pairing code, Approve / Reject.
3. Settings — camera & video, audio, preferred connection.

## What is implemented in the Android UI now
- Dark teal theme, rounded bottom panel, LIVE badge with elapsed timer,
  resolution/FPS/camera overlay, quality chips, front/back + flash,
  big Start/Stop Streaming button, pairing Approve/Reject dialog.
- Transport pills state only what is true: Wi-Fi/USB server listening,
  Bluetooth for discovery/pairing/control only (never video).

## Windows screens in the design (added 22 Dec 2026)
4. Desktop Dashboard — sidebar, live preview, virtual-camera-ready bar,
   resolution/FPS/bitrate/latency cards, connected-phone card, transport states.
5. Desktop Devices — saved phones, nearby devices, pair-with-code card.
6. Desktop Settings — virtual camera options, resolution/FPS/quality,
   audio input, auto-connect.

## What is implemented in the Windows UI now
- `MainWindow.xaml` + `MainWindow.xaml.cs` implement all 3 working pages matching
  the approved Stitch design (`#0B0F12`, `#0E1418`, `#151D22`, `#1E2A31`,
  `#2DD4BF`, `#E5484D`):
  - **Dashboard**: live preview, dynamic `STANDBY` / `● LIVE mm:ss` badge,
    6-digit pairing-code overlay, real measured stats overlay and 4 metric cards
    (Resolution, Measured FPS, RTT Latency via `ping`/`pong`, Bitrate in Mbps),
    connected-phone telemetry card (battery % & temperature °C), device list,
    USB `adb forward`, live quality/front/flash controls, virtual camera
    registration badge.
  - **Devices**: saved SQLite devices (use / revoke token / forget), manual IP
    connect, Bluetooth paired SPP device scan (control only), connection history.
  - **Settings**: OBS UDP relay toggle, auto-discover on startup, 6-digit
    pairing-code toggle, FFmpeg path & auto-detection check, DirectShow
    registration check + folder launcher, SQLite DB path & clear history.

## What is implemented in the Android UI now
- Dark teal theme, rounded bottom sheet, dynamic `Ready` / `● LIVE mm:ss` badge,
  resolution/FPS/camera overlay, connected-PC card with local IP & Bluetooth
  status, scrollable quality chips, front/back + torch (flash-capability aware),
  big Start/Stop button, pairing approval dialog with optional 6-digit code,
  Settings modal (keep screen on, local IP, BT state, device ID, revoke pairing),
  persistent DataStore settings, localized English + Arabic strings, custom
  adaptive launcher icon, and foreground camera service with Stop notification.

## Out of scope for MVP (documented honestly)
- 4K streaming and microphone audio streaming are outside Protocol v1 presets
  (max 1080p@30 / 720p@60, video only) and require protocol + encoder work.
- Media Foundation / AVStream virtual camera driver requires EV code signing
  and Microsoft attestation signing (future work beyond DirectShow COM filter).
