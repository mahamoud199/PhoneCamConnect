# PhoneCam Connect

Turn any Android phone camera into a **100% offline Windows 10/11 virtual webcam** named **`PhoneCam Connect`** for Zoom, Google Meet, Microsoft Teams, OBS Studio, Discord, and web browsers.

- **No cloud server, no account, no mandatory video storage.**
- **Transports:** Wi-Fi / Hotspot (H.264), USB via `adb forward` (lowest latency), **Smart Bluetooth Bootstrap** (pairs over RFCOMM, fetches prioritized phone IPs, auto-connects & rescues dropped sessions), and **standalone Bluetooth H.264** (`512×288 @ 15 FPS` adaptive) when no Wi-Fi/USB is available.
- **Full Bilingual UI:** **English (LTR)** & **Arabic (RTL)** on both Windows (live switcher + System Tray) and Android (automatic system locale).

> **العربية:** تطبيق مفتوح المصدر يحوّل كاميرا هاتف Android إلى كاميرا ويب افتراضية باسم `PhoneCam Connect` على ويندوز (Zoom / Meet / Teams / OBS / Discord / المتصفحات)، أوفلاين بالكامل وبدون خادم سحابي، مع دعم **العربية (RTL)**، وضع **البلوتوث الذكي + بث بلوتوث H.264**، وترميز مباشر **`Zero-Copy Surface`**.

## Screenshots

| Windows dashboard (live 1080p30, 3 ms over USB) | Android app (Arabic RTL) |
|---|---|
| ![Windows dashboard](docs/screenshots/windows-dashboard.png) | ![Android app](docs/screenshots/android-app.jpg) |

| Devices & history | Settings & diagnostics | OBS virtual camera |
|---|---|---|
| ![Devices](docs/screenshots/windows-devices.png) | ![Settings](docs/screenshots/windows-settings.png) | ![OBS](docs/screenshots/obs-virtual-camera.png) |

---

## Download (GitHub Releases)

Grab ready-to-run binaries from the **Releases** page (recommended — do not commit binaries to Git):
- **`PhoneCamConnect.exe`** — Single-file Windows client (`x64`, requires `.NET 8 Desktop Runtime`) with embedded `ffmpeg.exe`, DirectShow filters (`x64` & `x86`), and AppContainer-friendly registration script.
- **`PhoneCamConnect-android-debug.apk`** — Android app (`minSdk 26` / Android 8.0+, `targetSdk 34`).
- **`PhoneCamConnectFilter-x64.dll` / `x86.dll` + `register_camera.bat`** — Standalone DirectShow virtual camera assets.
- **`SHA256SUMS.txt`** — Checksums for all release binaries.

---

## Key Features

### Android (`android/` — Kotlin, Jetpack Compose, CameraX, OpenGL ES 2.0)
- **Zero-Copy GPU Encoding (`SurfaceEncoderBridge`):** Streams CameraX `Preview` (`GL_TEXTURE_EXTERNAL_OES`) directly into `MediaCodec.createInputSurface()` via `EGL14`/`GLES20` — eliminates CPU YUV copying, slashes latency & phone thermals, performs exact aspect-ratio center-crop, and falls back gracefully to `YuvConverter` / `getInputImage` if EGL is unavailable.
- **Low-Latency Hardware AVC Encoder:** Prefers hardware encoders (`isHardwareAccelerated`), sets `KEY_LATENCY = 1`, `KEY_MAX_B_FRAMES = 0`, `KEY_LOW_LATENCY = 1`, live `PARAMETER_KEY_VIDEO_BITRATE` updates, PTS monotonicity guard, and real `CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES` lookup per lens.
- **Bluetooth Control + Standalone BT H.264:** Authenticated RFCOMM SPP server (`BroadcastReceiver` auto-restart, synchronized full-duplex writes), `get_network_info` bootstrap, legacy JPEG fallback, and raw binary **`PCC1` H.264** over RFCOMM with IDR-aligned congestion resync.
- **Security & UX:** Multi-PC `TrustedPc` store (DataStore) with individual revoke, constant-time token comparison (`MessageDigest.isEqual`), 60s pairing timeout, foreground `StreamingService` with 4h partial `WakeLock`, automatic orientation detection (`targetRotation` + `rotationDegrees`), OLED dim overlay, CameraX/Camera2 zoom/EV/AWB/AF controls, and full EN/AR strings.

### Windows Client (`windows/PhoneCamConnect/` — C# .NET 8 WPF)
- **Unified Control Transport:** `TcpControlTransport` + `BluetoothControlTransport` (parallel uncached SDP discovery, `btdev:` fallback, 64 KB buffered demuxer for JSON + binary `PCC1` H.264).
- **Resilient Low-Latency Pipeline:** `ArrayPool<byte>` zero-churn decoding in `FfmpegDecoder` (`-avioflags direct`), `H264SpsParser` resolution-switch guard, auto-reconnect with exponential backoff & BT IP refresh, and `ObsRelay` (`udp://127.0.0.1:47813`) caching SPS/PPS before IDR keyframes.
- **Studio & Privacy Tools:** Privacy Pause, Freeze Frame, PNG Snapshot, local MP4 Recording (`-c:v copy` stream-copy), pure Win32 System Tray icon, remote Zoom/EV/WB/AF/Focus controls, thermal warning banner (`>= 42°C`), live EN/AR (RTL) switching (preserving LTR for IPs/paths/codes/logs), SQLite history & custom `VideoProfiles`, and UAC-elevated Camera Registration / Firewall helpers.

### DirectShow Virtual Camera (`windows/directshow/` — Pure Win32/COM C++)
- Zero dependency on `strmbase.lib`!
- Builds cleanly for **x64 & x86** with 12 capabilities (**`RGB32`**, **`YUY2`**, and **`NV12`**), `timeBeginPeriod(1)` frame pacing, cached standby slate, and seqlock sequence-number output caching.
- `register_camera.bat` grants `ALL APPLICATION PACKAGES` (`S-1-15-2-1`) and `ALL RESTRICTED APPLICATION PACKAGES` (`S-1-15-2-2`) read/execute ACLs so sandboxed browsers and Microsoft Store apps (e.g. MSIX Firefox) can load the filter.

### Protocol v2 (`shared/protocol/PROTOCOL.md` + 15 JSON schemas)
- Backward-compatible with v1.
- Control: JSON-lines over TCP `47811` or Bluetooth RFCOMM SPP (`hello`, `pair_request`, `get_network_info`, `camera_config`, `camera_control`, `request_keyframe`, `bt_video_*`, `bt_h264_*`, `ping`/`pong`).
- Video: Binary `PCC1` H.264 packets over TCP `47812` (strictly gated by active paired session IP) or RFCOMM.
- Discovery: UDP `47810`.

---

## Quick Start

1. **Register the virtual camera once (Run as Administrator):**
   - From the Windows app: **Settings → Register Camera (Admin)**
   - Or right-click `register_camera.bat` → *Run as administrator*.
2. **Install the Android APK:**
   ```powershell
   adb install -r PhoneCamConnect-android-debug.apk
   ```
   *(Or copy the APK to your phone and install it directly.)*
3. **Run `PhoneCamConnect.exe`** on Windows (requires `.NET 8 Desktop Runtime`).
4. **Connect:**
   - **Bluetooth Smart Bootstrap:** Pair phone & PC once in Windows Bluetooth settings, then click **Connect via Bluetooth (Smart Bootstrap)** — automatically fetches your phone's USB-tether / Hotspot / Wi-Fi IP (or falls back to standalone **BT H.264**!).
   - **Wi-Fi / Hotspot:** Click **Discover Wi-Fi** (or enter IP under **Devices**) and approve the 6-digit code on your phone.
   - **USB (lowest latency):** Enable USB debugging and click **USB (auto adb)**.
5. **Select `PhoneCam Connect`** in Zoom, Meet, Teams, Discord, OBS, or your browser.
   - *Tip for browsers (Chrome / Firefox):* If a browser keeps opening your built-in webcam, clear the site's camera permission and pick **`PhoneCam Connect`** (in Chrome you can set it globally at `chrome://settings/content/camera`). Note: if a phone camera sensor only supports 30 FPS max in hardware, `Smooth 1280×720 @60` will run at the sensor's highest supported rate (30 FPS).

---

## Repository Layout

```text
android/               Kotlin + Jetpack Compose + CameraX + EGL/GLES20 app (Gradle 8.9)
windows/
  PhoneCamConnect/     C# .NET 8 WPF client, SQLite, Bluetooth RFCOMM, FFmpeg decoder, OBS relay
  directshow/          Pure Win32/COM DirectShow virtual camera filter (x64 & x86)
shared/protocol/       PROTOCOL.md (v2) + 15 JSON schemas
tools/fake_phone.py    Python fake-phone simulator for automated testing
tests/test_protocol.py End-to-end protocol & security test suite
docs/                  Architecture, design, EN/AR user guides, test plan, acceptance criteria
build_all.ps1          One-command build & verification script
```

---

## Building from Source

### Prerequisites
- **Windows:** Visual Studio 2022 (C++ Desktop workload + CMake), `.NET 8 SDK`, `FFmpeg` (optional for bundling via `-p:FfmpegBundlePath=...`).
- **Android:** JDK 17, Android SDK (API 34).
- **Tests:** Python 3.9+.

```powershell
# Build DirectShow (x64 & x86), Windows WPF Release, Android Debug APK & run tests
powershell -ExecutionPolicy Bypass -File .\build_all.ps1

# Override tool root (default is D:\dev_tools)
powershell -ExecutionPolicy Bypass -File .\build_all.ps1 -ToolsRoot "C:\dev_tools"

# Publish standalone single-file Windows EXE (bundles ffmpeg.exe + DirectShow DLLs)
dotnet publish .\windows\PhoneCamConnect\PhoneCamConnect.csproj `
  -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:BundleTools=true -p:FfmpegBundlePath="C:\path\to\ffmpeg.exe"
```

---

## Security & Privacy
- 100% local network / USB / Bluetooth — zero telemetry, zero cloud servers.
- First-time pairing requires explicit on-phone approval (optional 6-digit visual confirmation code) and issues a revocable 32-byte token (constant-time verification).
- TCP `47812` video port rejects unpaired peers.
- Persistent `LIVE` badge + Stop button on both phone screen and Android foreground notification.

---

## License

- Source code: **[MIT License](LICENSE)**
- Third-party components (including the GPLv3 prebuilt FFmpeg binary in the release EXE): see **[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)**.
