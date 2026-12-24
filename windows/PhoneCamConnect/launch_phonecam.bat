@echo off
setlocal
set "APP_DIR=%~dp0bin\Release\net8.0-windows10.0.19041.0"
if not exist "%APP_DIR%\PhoneCamConnect.exe" (
    echo PhoneCamConnect.exe not found. Build Release first.
    pause
    exit /b 1
)
where dotnet >nul 2>&1
if errorlevel 1 (
    if exist "D:\dev_tools\dotnet\dotnet.exe" (
        set "DOTNET_ROOT=D:\dev_tools\dotnet"
        set "PATH=D:\dev_tools\dotnet;%PATH%"
    )
)
start "" "%APP_DIR%\PhoneCamConnect.exe"
