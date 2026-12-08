#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Presenter)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$run=[IO.Path]::GetFullPath((Join-Path $repo ('../.airhand-build/winui3/video-handoff-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))))
[void][IO.Directory]::CreateDirectory($run)
$saved=$env:PATH
try{
 if(!(Get-Command cl.exe -ErrorAction SilentlyContinue)){
  $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
  $vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
 }
 $exe=Join-Path $run 'video-handoff.exe'
 & cl.exe /nologo /std:c++17 /EHsc /utf-8 /MT /O2 (Join-Path $PSScriptRoot 'video-handoff.cpp') "/Fo$(Join-Path $run 'video-handoff.obj')" "/Fe$exe"
 if($LASTEXITCODE-ne0){throw 'Independent-container test build failed'}
 foreach($case in @(@{file='test-1440p60.h264';codec=0},@{file='test-1440p60.hevc';codec=1})){
  $fixture=[IO.Path]::GetFullPath((Join-Path $repo ('../.airhand-build/native-decoder/runtime/'+$case.file)))
  & $exe ([IO.Path]::GetFullPath($Presenter)) $fixture $case.codec | Tee-Object -FilePath (Join-Path $run ($case.file+'.json'))|Out-Host
  if($LASTEXITCODE-ne0){throw ('Independent-container test failed: '+$case.file)}
 }
 Write-Host ('Evidence: '+$run)
}finally{$env:PATH=$saved}
