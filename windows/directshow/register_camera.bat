@echo off
setlocal
REM Register PhoneCam Connect DirectShow virtual camera (both x64 and x86).
REM Must be run as Administrator.
net session >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Please run this script as Administrator.
    pause
    exit /b 1
)

set "SCRIPT_DIR=%~dp0"
set "DLL64="
if exist "%SCRIPT_DIR%build-x64\Release\PhoneCamConnectFilter.dll" set "DLL64=%SCRIPT_DIR%build-x64\Release\PhoneCamConnectFilter.dll"
if not defined DLL64 if exist "%SCRIPT_DIR%x64\PhoneCamConnectFilter.dll" set "DLL64=%SCRIPT_DIR%x64\PhoneCamConnectFilter.dll"
if defined DLL64 (
    echo Registering x64 filter...
    icacls "%DLL64%" /grant "*S-1-15-2-1:(RX)" /grant "*S-1-15-2-2:(RX)" >nul 2>&1
    "%SystemRoot%\System32\regsvr32.exe" /s "%DLL64%"
    if errorlevel 1 (echo [ERROR] x64 registration failed) else (echo [OK] x64 PhoneCam Connect registered)
) else (
    echo [WARN] x64 PhoneCamConnectFilter.dll not found.
)

set "DLL86="
if exist "%SCRIPT_DIR%build-x86\Release\PhoneCamConnectFilter.dll" set "DLL86=%SCRIPT_DIR%build-x86\Release\PhoneCamConnectFilter.dll"
if not defined DLL86 if exist "%SCRIPT_DIR%x86\PhoneCamConnectFilter.dll" set "DLL86=%SCRIPT_DIR%x86\PhoneCamConnectFilter.dll"
if defined DLL86 (
    echo Registering x86 filter...
    icacls "%DLL86%" /grant "*S-1-15-2-1:(RX)" /grant "*S-1-15-2-2:(RX)" >nul 2>&1
    "%SystemRoot%\SysWOW64\regsvr32.exe" /s "%DLL86%"
    if errorlevel 1 (echo [ERROR] x86 registration failed) else (echo [OK] x86 PhoneCam Connect registered)
) else (
    echo [WARN] x86 PhoneCamConnectFilter.dll not found.
)

echo Done. Restart Zoom / Teams / OBS / Discord to see "PhoneCam Connect".
pause
