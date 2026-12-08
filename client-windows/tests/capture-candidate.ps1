#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Config,[string]$BuildRoot=(Join-Path $PSScriptRoot '../../../.airhand-build/winui3'),[ValidateSet('Debug','Release')][string]$Configuration='Release')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
throw 'Historical automated launch is disabled. Use tests/test-ui-assertions.ps1 with its single-instance/activity/input guards; real input scenarios require separate target/sequence/duration authorization.'
$BuildRoot=[IO.Path]::GetFullPath($BuildRoot);$Config=(Get-Item -LiteralPath $Config).FullName
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;using System.Runtime.InteropServices;
public class CandidateCapture{
 [StructLayout(LayoutKind.Sequential)]public struct Rect{public int L,T,R,B;}
 [DllImport("user32.dll")]public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
 [DllImport("user32.dll")]public static extern bool GetWindowRect(IntPtr h,out Rect r);
 [DllImport("user32.dll")]public static extern bool PrintWindow(IntPtr h,IntPtr dc,uint flags);
}
'@
$prior=[CandidateCapture]::SetThreadDpiAwarenessContext([IntPtr](-4));$process=$null
try{
 $process=Start-Process -FilePath (Join-Path $BuildRoot "app-$Configuration/Airhand.WinUI.exe") -ArgumentList @('--isolated-config',('"'+$Config+'"'),'--exit-on-console-close') -PassThru
 Start-Sleep -Seconds 4;$process.Refresh();if($process.HasExited-or$process.MainWindowHandle-eq0){throw 'No candidate window'}
 $r=New-Object CandidateCapture+Rect;[void][CandidateCapture]::GetWindowRect($process.MainWindowHandle,[ref]$r)
 $bitmap=[Drawing.Bitmap]::new($r.R-$r.L,$r.B-$r.T);$g=[Drawing.Graphics]::FromImage($bitmap)
 try{$dc=$g.GetHdc();try{$ok=[CandidateCapture]::PrintWindow($process.MainWindowHandle,$dc,2)}finally{$g.ReleaseHdc($dc)};if(!$ok){throw 'PrintWindow failed'}
 $file=Join-Path $BuildRoot 'candidate-console.png';$bitmap.Save($file,[Drawing.Imaging.ImageFormat]::Png);Write-Host "Captured $file"
 }finally{$g.Dispose();$bitmap.Dispose()}
}finally{
 try{if($process-and!$process.HasExited){[void]$process.CloseMainWindow();if(!$process.WaitForExit(15000)){$process.Kill();throw 'Preview did not exit'}}}
 finally{[void][CandidateCapture]::SetThreadDpiAwarenessContext($prior)}
}
