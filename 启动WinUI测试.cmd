@echo off
where pwsh >nul 2>nul
if errorlevel 1 (
  echo PowerShell 7.4+ is required. Run run-winui.ps1 from PowerShell 7.
  pause
  exit /b 1
)
pwsh -NoProfile -File "%~dp0run-winui.ps1" %*
if errorlevel 1 pause
