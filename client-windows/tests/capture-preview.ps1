#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Fixture,
    [string]$BuildRoot = (Join-Path $PSScriptRoot '../../../.airhand-build/winui3'),
    [ValidateRange(1,30)][int]$DelaySeconds = 3
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
throw 'Historical automated launch is disabled. Use tests/test-ui-assertions.ps1 with its single-instance/activity/input guards; real input scenarios require separate target/sequence/duration authorization.'
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$Fixture = (Get-Item -LiteralPath $Fixture).FullName
Add-Type -AssemblyName System.Drawing
if (-not ('AirhandPreviewCapture' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public class AirhandPreviewCapture {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L,T,R,B; }
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
}
'@
}
$prior = [AirhandPreviewCapture]::SetThreadDpiAwarenessContext([IntPtr](-4))
$process = $null
try {
    $process = Start-Process -FilePath (Join-Path $BuildRoot 'app-Debug/Airhand.WinUI.exe') `
        -ArgumentList @('--preview-fixture', ('"' + $Fixture + '"')) -PassThru
    Start-Sleep -Seconds $DelaySeconds
    $process.Refresh()
    if ($process.HasExited -or $process.MainWindowHandle -eq 0) { throw 'No preview window' }
    $rect = New-Object AirhandPreviewCapture+Rect
    if (-not [AirhandPreviewCapture]::GetWindowRect($process.MainWindowHandle, [ref]$rect)) { throw 'GetWindowRect failed' }
    $bitmap = [Drawing.Bitmap]::new($rect.R-$rect.L, $rect.B-$rect.T)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $dc = $graphics.GetHdc()
        try { $captured = [AirhandPreviewCapture]::PrintWindow($process.MainWindowHandle, $dc, 2) }
        finally { $graphics.ReleaseHdc($dc) }
        if (-not $captured) { throw 'PrintWindow failed' }
        $file = Join-Path $BuildRoot 'preview.png'
        $bitmap.Save($file, [Drawing.Imaging.ImageFormat]::Png)
        @{ width = $bitmap.Width; height = $bitmap.Height; dpi = [AirhandPreviewCapture]::GetDpiForWindow($process.MainWindowHandle);
            fixture = [IO.Path]::GetFileName($Fixture); capturedUtc = [DateTime]::UtcNow.ToString('o') } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $BuildRoot 'preview.json') -Encoding utf8
        Write-Host "Preview captured: $file ($($rect.R-$rect.L)x$($rect.B-$rect.T)); inspect pixels before claiming visual verification"
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
} finally {
    try {
        if ($process -and -not $process.HasExited) {
            [void]$process.CloseMainWindow()
            if (-not $process.WaitForExit(10000)) { $process.Kill(); throw 'Preview teardown timed out' }
        }
    } finally { [void][AirhandPreviewCapture]::SetThreadDpiAwarenessContext($prior) }
}
