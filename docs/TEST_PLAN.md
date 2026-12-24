# Test Plan

## Automated (this repo)
- tests/test_protocol.py: frame header encode/decode round-trip, JSON schema sanity,
  control message shapes. Run: `python3 tests/test_protocol.py`

## Manual acceptance (needs an Android phone + Windows 10/11 PC)
1. Install APK; preview shows; front/back switch works; flash toggles (back cam).
2. Windows app discovers phone on same Wi-Fi within 5 s.
3. First connect shows pairing approval on phone; reject blocks, approve connects.
4. Start stream: preview on PC < 300 ms latency Wi-Fi, < 100 ms USB (measure clap test).
5. Each preset applies (check stats panel resolution/FPS).
6. Register DirectShow filter (admin), open Zoom/Meet/Teams/OBS/Discord:
   "PhoneCam Connect" appears and shows live video.
7. OBS fallback: Media Source udp://127.0.0.1:47813, Start Virtual Camera.
8. Stop from phone ends PC preview; stop from PC ends phone streaming indicator.
9. Revoke pairing token on phone; PC must re-approve.
10. 30-minute soak: no crash, battery/temperature reported in device_status.
