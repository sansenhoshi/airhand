#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Presenter,[switch]$NoCompile)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$root=[IO.Path]::GetFullPath((Join-Path $repo '../.airhand-build/winui3/switch-bench'))
[void][IO.Directory]::CreateDirectory($root);$exe=Join-Path $root 'switch-latency.exe'
$saved=$env:PATH
try{
 if(!$NoCompile){
  if(!(Get-Command cl.exe -ErrorAction SilentlyContinue)){
   $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
   $vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
   & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
  }
  & cl.exe /nologo /std:c++17 /EHsc /utf-8 /MT /O2 (Join-Path $PSScriptRoot 'switch-latency.cpp') "/Fo$(Join-Path $root 'switch-latency.obj')" "/Fe$exe"
  if($LASTEXITCODE-ne0){throw 'Switch latency benchmark compile failed'}
 }
 foreach($case in @(@{file='test-1440p60.h264';codec=0},@{file='test-1440p60.hevc';codec=1})){
  $fixture=Join-Path $repo ('../.airhand-build/native-decoder/runtime/'+$case.file)
  & $exe ([IO.Path]::GetFullPath($Presenter)) ([IO.Path]::GetFullPath($fixture)) $case.codec
  if($LASTEXITCODE-ne0){throw ('Native switch benchmark failed: '+$case.file)}
 }
}finally{$env:PATH=$saved}
