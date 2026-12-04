<#
.SYNOPSIS
Validate the Windows client; package it only when -Package is explicitly supplied.
.EXAMPLE
pwsh -ExecutionPolicy Bypass -File .\build-windows.ps1
.EXAMPLE
pwsh -ExecutionPolicy Bypass -File .\build-windows.ps1 -Package -HardwareColorCheck
.NOTES
Uses package-lock.json and Cargo.lock. Never installs the built application.
Optional local relay settings: ../.airhand-build/windows-build-settings.json
with properties server and serverFingerprint. Explicit parameters take precedence.
#>
#requires -Version 7.4
[CmdletBinding()]
param(
    [switch]$Package,
    [switch]$HardwareColorCheck,
    [string]$BuildRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) '.airhand-build'),
    [string]$Server = $env:AIRHAND_SERVER,
    [string]$ServerFingerprint = $env:AIRHAND_SERVER_FP
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Native programs may write ordinary progress messages to stderr.
$PSNativeCommandUseErrorActionPreference = $false
$repo = $PSScriptRoot
$client = Join-Path $repo 'client'
$desktop = Join-Path $client 'src-tauri'
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$settingsPath = Join-Path $BuildRoot 'windows-build-settings.json'
if (Test-Path -LiteralPath $settingsPath) {
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if (-not $Server) { $Server = $settings.server }
    if (-not $ServerFingerprint) { $ServerFingerprint = $settings.serverFingerprint }
}
if ($ServerFingerprint) {
    $ServerFingerprint = $ServerFingerprint -replace '[:\s]', ''
    if ($ServerFingerprint -notmatch '^[0-9a-fA-F]{64}$') { throw 'Invalid relay certificate SHA-256 fingerprint.' }
}
if ($Package -and (-not $Server -or -not $ServerFingerprint)) {
    throw 'Packaging requires -Server and -ServerFingerprint, environment values, or local build settings.'
}

$stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ')
$run = Join-Path $BuildRoot "windows-$stamp"
New-Item -ItemType Directory -Path $run -Force | Out-Null

function Invoke-Logged {
    param([string]$Name, [string]$Program, [string[]]$Arguments)
    Write-Host "`n=== $Name ==="
    & $Program @Arguments 2>&1 | Tee-Object -FilePath (Join-Path $run "$Name.log") | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Name failed (exit $LASTEXITCODE). See $run" }
}

$savedEnvironment = @{}
foreach ($name in @('PATH', 'CARGO_HOME', 'RUSTUP_HOME', 'CARGO_TARGET_DIR', 'AIRHAND_SERVER', 'AIRHAND_SERVER_FP')) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
Push-Location $repo
try {
    if (Test-Path -LiteralPath (Join-Path $BuildRoot 'cargo/bin/cargo.exe')) {
        $env:CARGO_HOME = Join-Path $BuildRoot 'cargo'
        $env:RUSTUP_HOME = Join-Path $BuildRoot 'rustup'
        $env:PATH = "$(Join-Path $env:CARGO_HOME 'bin');$env:PATH"
    }
    $env:CARGO_TARGET_DIR = Join-Path $BuildRoot 'desktop-target'
    if ($Server) { $env:AIRHAND_SERVER = $Server }
    if ($ServerFingerprint) { $env:AIRHAND_SERVER_FP = $ServerFingerprint }
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio C++ Build Tools were not found.' }
        $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($LASTEXITCODE -ne 0 -or -not $vs) { throw 'An x64 MSVC toolchain is required.' }
        & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
    }
    $node = (Get-Command node.exe -ErrorAction Stop).Source
    $cargo = (Get-Command cargo.exe -ErrorAction Stop).Source
    $compiler = (Get-Command cl.exe -ErrorAction Stop).Source
    if ($HardwareColorCheck -and -not (Get-Command ffprobe.exe -ErrorAction SilentlyContinue)) {
        throw '-HardwareColorCheck requires ffprobe on PATH.'
    }

    Set-Location $client
    # Do not use pnpm exec here: it can install from a different pnpm lockfile.
    $npm = Get-Command npm.cmd -ErrorAction SilentlyContinue
    if ($npm) {
        Invoke-Logged 'dependencies' $npm.Source @('ci', '--ignore-scripts', '--no-audit', '--no-fund')
    } else {
        $pnpm = (Get-Command pnpm.cmd -ErrorAction Stop).Source
        Invoke-Logged 'dependencies' $pnpm @('--package', 'npm@11.7.0', 'dlx', 'npm', 'ci', '--ignore-scripts', '--no-audit', '--no-fund')
    }
    Invoke-Logged 'typecheck' $node @('node_modules/typescript/bin/tsc', '--noEmit')
    Invoke-Logged 'frontend-tests' $node @('--test', 'tests/*.test.ts')

    Set-Location $desktop
    Invoke-Logged 'desktop-tests' $cargo @('test', '--locked', '--lib')
    if ($HardwareColorCheck) {
        Invoke-Logged 'encoder-color' $cargo @('test', '--locked', '--lib', 'hardware_bitstream_signals_bt709_limited_range', '--', '--ignored', '--nocapture')
    }
    Set-Location $client
    foreach ($regression in @('native-color', 'native-cursor')) {
        $regressionExe = Join-Path $run "$regression.exe"
        Invoke-Logged "$regression-build" $compiler @('/nologo', '/std:c++17', '/EHsc', '/utf-8', '/DUNICODE', '/D_UNICODE',
            "tests/$regression.cpp", "/Fo$(Join-Path $run "$regression.obj")", "/Fe$regressionExe",
            'd3d11.lib', 'dxgi.lib', 'mfplat.lib', 'mf.lib', 'mfuuid.lib', 'ole32.lib', 'user32.lib', 'gdi32.lib', 'comctl32.lib')
        Invoke-Logged $regression $regressionExe @()
    }

    if (-not $Package) {
        Write-Host "`nValidation passed. No installer was built. Logs: $run"
        return
    }

    $config = Join-Path $run 'tauri-build.json'
    @{ build = @{ beforeBuildCommand = 'node node_modules/typescript/bin/tsc --noEmit && node node_modules/vite/bin/vite.js build' } } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config -Encoding UTF8
    $started = [DateTime]::UtcNow
    Invoke-Logged 'package' $node @('node_modules/@tauri-apps/cli/tauri.js', 'build', '--bundles', 'nsis', '--config', $config)
    $app = Get-Content -LiteralPath (Join-Path $desktop 'tauri.conf.json') -Raw | ConvertFrom-Json
    $filename = "$($app.productName)_$($app.version)_x64-setup.exe"
    $source = Get-Item -LiteralPath (Join-Path $env:CARGO_TARGET_DIR "release/bundle/nsis/$filename")
    if ($source.LastWriteTimeUtc -lt $started) { throw 'The expected installer was not refreshed by this build.' }
    $installer = Join-Path $run $filename
    Copy-Item -LiteralPath $source.FullName -Destination $installer
    $hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
    if ($hash -ne (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash) { throw 'Installer copy verification failed.' }
    @{ installer = $installer; sha256 = $hash; bytes = $source.Length; server = $Server;
        serverFingerprint = $ServerFingerprint; builtUtc = [DateTime]::UtcNow.ToString('o') } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'release.json') -Encoding UTF8
    Write-Host "`nInstaller: $installer`nSHA256: $hash`nLogs: $run"
} finally {
    Pop-Location
    foreach ($name in $savedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name], 'Process')
    }
}
