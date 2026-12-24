@echo off
setlocal
REM Unregister PhoneCam Connect DirectShow virtual camera (both x64 and x86).
REM Must be run as Administrator.
net session >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Please run this script as Administrator.
    pause
    exit /b 1
)

set "SCRIPT_DIR=%~dp0"
for %%P in (
    "%SCRIPT_DIR%build-x64\Release\PhoneCamConnectFilter.dll"
    "%SCRIPT_DIR%x64\PhoneCamConnectFilter.dll"
) do (
    if exist %%P (
        "%SystemRoot%\System32\regsvr32.exe" /u /s %%P
        echo [OK] Unregistered x64: %%P
    )
)
for %%P in (
    "%SCRIPT_DIR%build-x86\Release\PhoneCamConnectFilter.dll"
    "%SCRIPT_DIR%x86\PhoneCamConnectFilter.dll"
) do (
    if exist %%P (
        "%SystemRoot%\SysWOW64\regsvr32.exe" /u /s %%P
        echo [OK] Unregistered x86: %%P
    )
)
echo Done.
pause
