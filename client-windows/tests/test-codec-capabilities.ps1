#requires -Version 7.4
# Actual local MF/D3D11 decoder probing only; no windows, host, network or input.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$run=[IO.Path]::GetFullPath((Join-Path $repo ('../.airhand-build/winui3/codec-probe-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))))
[void][IO.Directory]::CreateDirectory($run)
$viewer=(Join-Path $repo 'client/src-tauri/src/native/viewer.cpp').Replace('\','/')
$source=Join-Path $run 'probe.cpp';$exe=Join-Path $run 'probe.exe'
@"
#include <iostream>
#include "$viewer"
int main() { const auto m=av_capabilities(); std::cout<<"{\"mask\":"<<m<<",\"h264\":"<<((m&1)?"true":"false")<<",\"h265\":"<<((m&2)?"true":"false")<<",\"av1\":"<<((m&4)?"true":"false")<<"}"<<std::endl; return (m&1)?0:1; }
"@|Set-Content -LiteralPath $source -Encoding utf8
$savedPath=$env:PATH
try{
 if(!(Get-Command cl.exe -ErrorAction SilentlyContinue)){
  $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
  $vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  if(!$vs){throw 'Visual Studio C++ tools are required'}
  & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
 }
 & cl.exe /nologo /std:c++17 /EHsc /utf-8 /DUNICODE /D_UNICODE /MT /O2 $source "/Fo$(Join-Path $run 'probe.obj')" "/Fe$exe" d3d11.lib dxgi.lib mfplat.lib mf.lib mfuuid.lib ole32.lib user32.lib gdi32.lib comctl32.lib shell32.lib delayimp.lib /link /DELAYLOAD:mfplat.dll /DELAYLOAD:mf.dll /IGNORE:4199 2>&1|Tee-Object -FilePath (Join-Path $run 'build.log')|Out-Host
 if($LASTEXITCODE-ne0){throw 'Local decoder probe build failed'}
 $result=& $exe
 if($LASTEXITCODE-ne0){throw 'Native Media Foundation decoder probing failed'}
 $result|Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
 Write-Output $result;Write-Host ('Local decoder evidence: '+$run)
}finally{$env:PATH=$savedPath}
