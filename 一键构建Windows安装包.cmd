@echo off
setlocal
pushd "%~dp0" || exit /b 1

where pwsh.exe >nul 2>nul
if errorlevel 1 (
    echo PowerShell 7.4 or later is required.
    popd
    pause
    exit /b 1
)

pwsh.exe -NoProfile -Command ^
    "$ErrorActionPreference = 'Stop';" ^
    "$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff';" ^
    "$buildRoot = Join-Path (Split-Path (Get-Location).Path -Parent) ('.airhand-build/windows-' + $stamp);" ^
    "& './client-windows/build.ps1' -Configuration Release -Core -Public -BuildRoot $buildRoot;" ^
    "& './client-windows/package-installer.ps1' -BuildRoot $buildRoot"

set "buildExitCode=%errorlevel%"
popd
if not "%buildExitCode%"=="0" echo Build failed with exit code %buildExitCode%.
pause
exit /b %buildExitCode%
