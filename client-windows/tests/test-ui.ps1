#requires -Version 7.4
[CmdletBinding()]
param([string]$BuildRoot=(Join-Path $PSScriptRoot '../../../.airhand-build/winui3'),[ValidateSet('Debug','Release')][string]$Configuration='Release',[string]$Filter='*')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
throw 'Historical automated launch is disabled. Use tests/test-ui-assertions.ps1 with its single-instance/activity/input guards; real input scenarios require separate target/sequence/duration authorization.'
$BuildRoot=[IO.Path]::GetFullPath($BuildRoot)
$run=Join-Path $BuildRoot ('ui-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
New-Item -ItemType Directory -Path $run | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;using System.Runtime.InteropServices;
public static class UiWindowCapture {
 [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L,T,R,B; }
 [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h,out Rect rect);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint msg,IntPtr w,IntPtr l);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
 [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h,IntPtr dc,uint flags);
}
'@
$prior=[UiWindowCapture]::SetThreadDpiAwarenessContext([IntPtr](-4))
$results=@()
try {
 foreach($case in @(
  @{name='connect-light';page='connect';theme='light';w=900;h=700},
  @{name='connect-dark';page='connect';theme='dark';w=900;h=700},
  @{name='connect-narrow';page='connect';theme='light';w=720;h=520},
  @{name='connect-wide';page='devices';theme='light';w=1200;h=850},
  @{name='pairing';page='pairing';theme='light';w=900;h=800},
  @{name='import';page='import';theme='light';w=900;h=850},
  @{name='local';page='local';theme='light';w=900;h=700},
  @{name='device';page='device';theme='light';w=1000;h=750},
  @{name='confirm';page='confirm';theme='light';w=900;h=700},
  @{name='settings-dark';page='settings';theme='dark';w=900;h=700},
  @{name='session';page='session';theme='light';w=900;h=700},
  @{name='session-narrow';page='session';theme='dark';w=480;h=300},
  @{name='control-center';page='control-center';theme='light';w=900;h=700},
  @{name='control-center-dark';page='control-center';theme='dark';w=900;h=700}
 )) {
  if($case.name -notlike $Filter){continue}
  $evidence=Join-Path $run ($case.name+'.json');$process=$null;$hwnd=[IntPtr]::Zero
  try {
   $process=Start-Process -FilePath (Join-Path $BuildRoot "app-$Configuration/Airhand.WinUI.exe") -ArgumentList @('--ui-preview','--ui-scenario',$case.page,'--ui-theme',$case.theme,'--ui-width',$case.w,'--ui-height',$case.h,'--evidence',('"'+$evidence+'"')) -PassThru
   $until=[DateTime]::UtcNow.AddSeconds(20)
   while(!(Test-Path -LiteralPath $evidence)) { if($process.HasExited-or[DateTime]::UtcNow-gt$until){throw "UI preview failed: $($case.name)"};Start-Sleep -Milliseconds 100 }
   $result=Get-Content -Raw -LiteralPath $evidence | ConvertFrom-Json
   if($result.exitCode-ne0){throw (Get-Content -Raw -LiteralPath $evidence)}
   Start-Sleep -Milliseconds 250;$process.Refresh();$hwnd=[IntPtr]$result.hwnd;[uint32]$owner=0;[void][UiWindowCapture]::GetWindowThreadProcessId($hwnd,[ref]$owner);if($owner-ne$process.Id){throw 'Window is not owned by the preview process'};if($hwnd-eq0){throw 'No owned window'}
   $rect=New-Object UiWindowCapture+Rect;[void][UiWindowCapture]::GetWindowRect($hwnd,[ref]$rect)
   $bitmap=[Drawing.Bitmap]::new($rect.R-$rect.L,$rect.B-$rect.T);$g=[Drawing.Graphics]::FromImage($bitmap)
   try { $dc=$g.GetHdc();try{$ok=[UiWindowCapture]::PrintWindow($hwnd,$dc,2)}finally{$g.ReleaseHdc($dc)};if(!$ok){throw 'PrintWindow failed'};$bitmap.Save((Join-Path $run ($case.name+'.png')),[Drawing.Imaging.ImageFormat]::Png) }
   finally{$g.Dispose();$bitmap.Dispose()}
   $results+=@{name=$case.name;assertions=$result.assertions.Count;width=$result.width;height=$result.height};Write-Host "PASS $($case.name)"
  } finally { if($process-and!$process.HasExited){if($hwnd-ne[IntPtr]::Zero){[void][UiWindowCapture]::PostMessage($hwnd,0x10,[IntPtr]::Zero,[IntPtr]::Zero)}else{[void]$process.CloseMainWindow()};if(!$process.WaitForExit(10000)){$process.Kill();throw 'UI preview did not close'}} }
 }
 @{exitCode=0;visualFixturesOnly=$true;cases=$results} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
 Write-Host "UI evidence: $run"
} finally { [void][UiWindowCapture]::SetThreadDpiAwarenessContext($prior) }
