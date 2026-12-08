#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$BuildRoot = (Join-Path $PSScriptRoot '../../.airhand-build/winui3'),
    [string]$CargoTargetDir = (Join-Path $PSScriptRoot '../../.airhand-build/desktop-target'),
    [ValidateRange(1024,65535)][int]$Port = 14433
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
throw 'Historical automated launch is disabled. Use tests/test-ui-assertions.ps1 with its single-instance/activity/input guards; real input scenarios require separate target/sequence/duration authorization.'
$PSNativeCommandUseErrorActionPreference = $false
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$CargoTargetDir = [IO.Path]::GetFullPath($CargoTargetDir)
$repo = Split-Path $PSScriptRoot -Parent
$cache = [IO.Path]::GetFullPath((Join-Path $repo '../.airhand-build'))
$app = Join-Path $BuildRoot 'app-Debug/Airhand.WinUI.exe'
if (-not (Test-Path -LiteralPath $app)) { throw 'Run client-windows/build.ps1 first' }
if (Get-NetUDPEndpoint -LocalPort $Port -ErrorAction SilentlyContinue) { throw "UDP $Port is occupied; select -Port" }
$run = Join-Path $BuildRoot ('authenticated-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
New-Item -ItemType Directory -Force -Path $run | Out-Null
$names = @('PATH','CARGO_HOME','RUSTUP_HOME','CARGO_TARGET_DIR','AIRHAND_SERVER','AIRHAND_SERVER_FP',
    'AIRHAND_LISTEN','AIRHAND_CERT','AIRHAND_KEY','AIRHAND_DB','AIRHAND_WINUI_PROBE_EXE','AIRHAND_WINUI_PROBE_EVIDENCE')
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$relay = $null
function Invoke-Checked([string]$Name, [string[]]$Arguments) {
    & cargo @Arguments 2>&1 | Tee-Object -FilePath (Join-Path $run "$Name.log") | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Name failed ($LASTEXITCODE); logs: $run" }
}
Push-Location $repo
try {
    if (Test-Path (Join-Path $cache 'cargo/bin/cargo.exe')) {
        $env:CARGO_HOME = Join-Path $cache 'cargo'; $env:RUSTUP_HOME = Join-Path $cache 'rustup'
        $env:PATH = "$env:CARGO_HOME/bin;$env:PATH"
    }
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if (-not $vs) { throw 'x64 Visual Studio C++ tools are required' }
        & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
    }
    $env:CARGO_TARGET_DIR = $CargoTargetDir
    Invoke-Checked 'relay-build' @('build','--locked','-p','airhand-server')
    $env:AIRHAND_LISTEN = "127.0.0.1:$Port"
    $env:AIRHAND_CERT = Join-Path $run 'relay-cert.pem'; $env:AIRHAND_KEY = Join-Path $run 'relay-key.pem'
    $env:AIRHAND_DB = Join-Path $run 'relay.db'
    $relay = Start-Process -FilePath (Join-Path $CargoTargetDir 'debug/airhand-server.exe') -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $run 'relay.out.log') -RedirectStandardError (Join-Path $run 'relay.err.log')
    $until = [DateTime]::UtcNow.AddSeconds(10)
    while (-not (Get-NetUDPEndpoint -LocalPort $Port -ErrorAction SilentlyContinue)) {
        if ($relay.HasExited -or [DateTime]::UtcNow -gt $until) { throw 'Local test relay failed to start' }
        Start-Sleep -Milliseconds 100
    }
    # Test config is in memory (config::path() == None). No installed identity or
    # user configuration is read/written, and no production service is started.
    $env:AIRHAND_SERVER = "127.0.0.1:$Port"; $env:AIRHAND_SERVER_FP = ''
    $env:AIRHAND_WINUI_PROBE_EXE = $app
    $env:AIRHAND_WINUI_PROBE_EVIDENCE = Join-Path $run 'winui.json'
    Set-Location (Join-Path $repo 'client/src-tauri')
    Invoke-Checked 'authenticated' @('test','--locked','--lib','e2e_winui_composition_authenticated_stream','--','--ignored','--nocapture','--test-threads=1')
    Write-Host "Authenticated WinUI probe passed; evidence: $run"
} finally {
    if ($relay -and -not $relay.HasExited) { $relay.Kill(); $relay.WaitForExit() }
    Pop-Location
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}
