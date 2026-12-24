# Third-Party Notices

The original source code of **PhoneCam Connect** is released under the [MIT License](LICENSE).

## Bundled / Referenced Third-Party Software

1. **FFmpeg (`ffmpeg.exe`, 9.1 essentials build by gyan.dev)**
   - **Used by:** Windows client (`FfmpegDecoder` & `SessionRecorder`) — embedded inside release `PhoneCamConnect.exe` when built with `-p:BundleTools=true`.
   - **License:** **GPLv3** (this specific prebuilt binary is configured with `--enable-gpl --enable-version3`).
   - **Source & builds:** https://ffmpeg.org/ and https://www.gyan.dev/ffmpeg/builds/
   - *Note:* If you redistribute a modified/proprietary fork, either comply with GPLv3 obligations or replace `ffmpeg.exe` with an LGPL build / let users supply their own `ffmpeg.exe` via Settings.

2. **Microsoft.Data.Sqlite (8.0.8)**
   - **License:** MIT License
   - **Source:** https://github.com/dotnet/efcore

3. **AndroidX / Jetpack Compose / CameraX / DataStore / Kotlinx Coroutines**
   - **License:** Apache License 2.0
   - **Source:** https://developer.android.com/jetpack
