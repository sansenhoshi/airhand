#requires -Version 7.4
# Deterministic publication/cancellation tests; no host, GPU, network or input.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$cache=[IO.Path]::GetFullPath((Join-Path $repo '../.airhand-build'))
$run=Join-Path $cache ('winui3/pipeline-output-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
[void][IO.Directory]::CreateDirectory($run)
$source=(Join-Path $repo 'client/src-tauri/src/host/pipeline_output.rs').Replace('\','/')
@("#[path = `"$source`"]",'mod pipeline_output;')|Set-Content -LiteralPath (Join-Path $run 'test.rs') -Encoding utf8
$names=@('PATH','CARGO_HOME','RUSTUP_HOME');$saved=@{};foreach($n in $names){$saved[$n]=[Environment]::GetEnvironmentVariable($n,'Process')}
try{
 if(!(Get-Command cl.exe -ErrorAction SilentlyContinue)){
  $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
  $vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
 }
 $env:CARGO_HOME=Join-Path $cache 'cargo';$env:RUSTUP_HOME=Join-Path $cache 'rustup';$env:PATH="$env:CARGO_HOME/bin;$env:PATH"
 $exe=Join-Path $run 'pipeline-output-tests.exe'
 & rustc.exe --edition=2024 --test -C target-feature=+crt-static (Join-Path $run 'test.rs') -o $exe
 if($LASTEXITCODE-ne0){throw 'Output fence tests did not compile'}
 & $exe --nocapture 2>&1|Tee-Object -FilePath (Join-Path $run 'result.log')|Out-Host
 if($LASTEXITCODE-ne0){throw 'Output fence tests failed'}
 Write-Host ('Evidence: '+$run)
}finally{foreach($n in $names){[Environment]::SetEnvironmentVariable($n,$saved[$n],'Process')}}
