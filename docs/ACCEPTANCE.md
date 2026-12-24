# Acceptance Criteria
- [x] Phone preview + front/back + presets + flash/focus code implemented & APK built (verify on physical phone)
- [x] Protocol discovery/pairing/config/ping-pong/framing verified in automated loopback tests (`tests/test_protocol.py`)
- [x] H.264 encode -> PCC1 TCP -> FFmpeg BGRA32 decode verified end-to-end with `fake_phone.py`
- [x] Windows preview + stats (resolution/FPS/RTT latency/bitrate) + Dashboard/Devices/Settings pages built & self-tested
- [x] DirectShow virtual camera filter built for both x64 and x86 & passed all 23 COM checks (`test_filter.exe`)
- [x] SQLite history/settings/devices/pairing tokens persist across restarts (verified by `PhoneCamConnect.exe --selftest`)
- [x] No internet server; no video storage; visible stop control + foreground notification Stop action on phone
- [ ] Admin `regsvr32` via `windows/directshow/register_camera.bat` + verify "PhoneCam Connect" in OBS / Zoom / Meet / Teams / Discord
- [ ] Install `app-debug.apk` on physical Android phone + Wi-Fi/USB clap-test latency + 30-minute soak test
