#requires -Version 7.4
# Pure config/DPAPI policy test: synthetic fixtures only, no GUI/core/host startup.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$cache=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.airhand-build'))
$saved=@{};foreach($name in @('CARGO_HOME','RUSTUP_HOME','CARGO_TARGET_DIR','PATH')){$saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
Push-Location (Join-Path $PSScriptRoot '..')
try{
 if(!(Get-Command cl.exe -ErrorAction SilentlyContinue)){
  $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
  $vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  if(!$vs){throw 'Visual Studio C++ tools are required'}
  & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
 }
 if(Test-Path (Join-Path $cache 'cargo/bin/cargo.exe')){$env:CARGO_HOME=Join-Path $cache 'cargo';$env:RUSTUP_HOME=Join-Path $cache 'rustup';$env:PATH="$env:CARGO_HOME/bin;$env:PATH"}
 $env:CARGO_TARGET_DIR=Join-Path $cache 'desktop-target'
 & cargo test --locked --release --manifest-path ../client/src-tauri/Cargo.toml --features winui-host --lib config::winui_source_profile_preserves_imported_identity_and_requires_explicit_mode -- --exact --test-threads=1
 if($LASTEXITCODE-ne0){throw 'Source profile policy test failed'}
}finally{Pop-Location;foreach($name in $saved.Keys){[Environment]::SetEnvironmentVariable($name,$saved[$name],'Process')}}
