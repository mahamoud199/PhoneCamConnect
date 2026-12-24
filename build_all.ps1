# Build and verify all PhoneCam Connect components (DirectShow x64/x86, Windows WPF, Android APK, Protocol tests).
param(
    [string]$ToolsRoot = "D:\dev_tools",
    [switch]$SkipAndroid,
    [switch]$SkipWindows,
    [switch]$SkipDirectShow
)

$ErrorActionPreference = "Stop"
$Root = $PSScriptRoot

New-Item -ItemType Directory -Force -Path "$ToolsRoot\tmp" | Out-Null
$env:TEMP = "$ToolsRoot\tmp"
$env:TMP = "$ToolsRoot\tmp"

Write-Host "=== 1. Protocol & Simulator Tests ===" -ForegroundColor Cyan
python "$Root\tests\test_protocol.py"
if ($LASTEXITCODE -ne 0) { throw "Protocol tests failed" }

if (-not $SkipDirectShow) {
    Write-Host "`n=== 2. DirectShow Filter (x64 & x86) ===" -ForegroundColor Cyan
    $cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source
    if (-not $cmake) {
        $cmake = "C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
    }
    $dsDir = "$Root\windows\directshow"
    foreach ($arch in @(@("x64", "x64"), @("x86", "Win32"))) {
        $out = "$dsDir\build-$($arch[0])"
        & $cmake -S $dsDir -B $out -G "Visual Studio 17 2022" -A $arch[1]
        if ($LASTEXITCODE -ne 0) { throw "CMake configure ($($arch[0])) failed" }
        & $cmake --build $out --config Release
        if ($LASTEXITCODE -ne 0) { throw "CMake build ($($arch[0])) failed" }
        & "$out\Release\test_filter.exe" "$out\Release\PhoneCamConnectFilter.dll"
        if ($LASTEXITCODE -ne 0) { throw "DirectShow test ($($arch[0])) failed" }
    }
}

if (-not $SkipWindows) {
    Write-Host "`n=== 3. Windows WPF App (Release) ===" -ForegroundColor Cyan
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
    if (-not $dotnet) { $dotnet = "$ToolsRoot\dotnet\dotnet.exe" }
    $env:DOTNET_ROOT = Split-Path -Parent $dotnet
    $env:DOTNET_CLI_HOME = "$ToolsRoot\dotnet_home"
    $env:NUGET_PACKAGES = "$ToolsRoot\nuget"
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    & $dotnet build "$Root\windows\PhoneCamConnect\PhoneCamConnect.csproj" -c Release
    if ($LASTEXITCODE -ne 0) { throw "Windows WPF build failed" }
    $ffmpeg = "$ToolsRoot\ffmpeg\ffmpeg.exe"
    $outDir = "$Root\windows\PhoneCamConnect\bin\Release\net8.0-windows10.0.19041.0"
    if (Test-Path $ffmpeg) {
        Copy-Item $ffmpeg "$outDir\ffmpeg.exe" -Force
    }
    $st = Start-Process -FilePath "$outDir\PhoneCamConnect.exe" -ArgumentList "--selftest" -Wait -PassThru -NoNewWindow
    if ($st.ExitCode -ne 0) { throw "Windows app self-test failed (exit $($st.ExitCode))" }
    if (Test-Path "$outDir\selftest_result.txt") { Get-Content "$outDir\selftest_result.txt" }
}

if (-not $SkipAndroid) {
    Write-Host "`n=== 4. Android APK (Debug) ===" -ForegroundColor Cyan
    $env:GRADLE_USER_HOME = "$ToolsRoot\gradle_home"
    Push-Location "$Root\android"
    try {
        .\gradlew.bat --no-daemon assembleDebug
        if ($LASTEXITCODE -ne 0) { throw "Android assembleDebug failed" }
    } finally {
        Pop-Location
    }
}

Write-Host "`nALL REQUESTED BUILDS & CHECKS PASSED." -ForegroundColor Green
