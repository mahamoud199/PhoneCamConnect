# DirectShow virtual camera "PhoneCam Connect"

Self-contained pure Win32/COM DirectShow source filter — **no dependency on
legacy DirectShow BaseClasses (`strmbase.lib`)**.

## Outputs (built with CMake + MSVC 2022 + Windows 10 SDK)
- `build-x64/Release/PhoneCamConnectFilter.dll` (for 64-bit Zoom / Teams / OBS / Chrome / Discord)
- `build-x86/Release/PhoneCamConnectFilter.dll` (for 32-bit apps)
- `test_filter.exe` (verifies COM exports, `IBaseFilter`, `IAMFilterMiscFlags`, `PIN_CATEGORY_CAPTURE`, `IAMStreamConfig`, `SetFormat`, `Pause`/`Stop`, and zero leaked COM references without requiring admin rights)

## Build
```powershell
cmake -S . -B build-x64 -G "Visual Studio 17 2022" -A x64
cmake --build build-x64 --config Release
.\build-x64\Release\test_filter.exe .\build-x64\Release\PhoneCamConnectFilter.dll

cmake -S . -B build-x86 -G "Visual Studio 17 2022" -A Win32
cmake --build build-x86 --config Release
.\build-x86\Release\test_filter.exe .\build-x86\Release\PhoneCamConnectFilter.dll
```

## Register / Unregister
Run `register_camera.bat` **as Administrator** (registers both x64 via
`System32\regsvr32.exe` and x86 via `SysWOW64\regsvr32.exe`).
Run `unregister_camera.bat` as Administrator to remove it cleanly.

After registration, restart Zoom / Google Meet / Teams / OBS / Discord and
select **"PhoneCam Connect"**. Normal apps do not need Administrator rights.

## Shared-memory contract
- Mapping name: `PhoneCamConnectFrame`
- Header (16 bytes, little-endian `int32`): `[width][height][sequence][heartbeatMs]`
  - `sequence` uses a seqlock pattern (odd while writing, even when complete)
  - `width = 0, height = 0` or stale `heartbeatMs` (> 3 s) shows the clean standby frame
- Pixels: top-down BGRA32, automatically flipped vertically to bottom-up `MEDIASUBTYPE_RGB32`
  and scaled if the meeting app negotiates a different resolution than the phone stream.

## Signing note
A DirectShow filter is a COM DLL — registration requires Administrator
rights, **not** kernel driver code-signing. Some Microsoft Store / MF-only apps
do not list DirectShow cameras; a Media Foundation / AVStream driver requires
an EV certificate and Microsoft attestation signing (future work).
