#requires -Version 7.4
# Default: synthetic GPU textures. -CaptureStartup explicitly times opening each
# attached DXGI output and releases its first frame without reading/saving pixels.
# Neither mode creates a window, uses a profile/network, or injects OS input.
[CmdletBinding()]
param([switch]$CaptureStartup)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$captureRequested=$CaptureStartup.IsPresent
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$run=[IO.Path]::GetFullPath((Join-Path $repo ('../.airhand-build/winui3/encoder-startup-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))))
[void][IO.Directory]::CreateDirectory($run)
$savedPath=$env:PATH
try{
 if(!(Get-Command cl.exe -ErrorAction SilentlyContinue)){
  $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
  $vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  if(!$vs){throw 'Visual Studio C++ tools are required'}
  & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
 }
 $exe=Join-Path $run 'encoder-startup.exe'
 & cl.exe /nologo /std:c++17 /EHsc /utf-8 /MT /O2 (Join-Path $PSScriptRoot 'encoder-startup.cpp') "/Fo$(Join-Path $run 'encoder-startup.obj')" "/Fe$exe" d3d11.lib dxgi.lib mfplat.lib mf.lib mfuuid.lib ole32.lib oleaut32.lib 2>&1|Tee-Object -FilePath (Join-Path $run 'build.log')|Out-Host
 if($LASTEXITCODE-ne0){throw 'Encoder startup benchmark build failed'}
 Write-Host ('Benchmark mode: '+$(if($captureRequested){'DXGI capture startup'}else{'synthetic MF encoder startup'}))
 $samples=if($captureRequested){& $exe '--capture-startup'}else{& $exe}
 $exitCode=$LASTEXITCODE
 $samples | Tee-Object -FilePath (Join-Path $run 'samples.jsonl') | Out-Host
 if($captureRequested-and!($samples|Select-String 'display_index')){throw 'Capture benchmark returned no capture samples'}
 if(!$captureRequested-and!($samples|Select-String 'first_key_ms')){throw 'Encoder benchmark returned no encoder samples'}
 if($exitCode-ne0){throw "Startup benchmark failed; see $run"}
 Write-Host ('Encoder startup evidence: '+$run)
}finally{$env:PATH=$savedPath}
