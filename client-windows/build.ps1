#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$BuildRoot = (Join-Path $PSScriptRoot '../../.airhand-build/winui3'),
    [switch]$UpdateLock,
    [switch]$NativeTests,
    [switch]$InputModelsOnly,
    [switch]$ResumeAssets,
    [switch]$ResumeCore,
    [switch]$Smoke,
    [switch]$Core,
    [string]$Fixture,
    [string]$Server = $env:AIRHAND_SERVER,
    [string]$ServerFingerprint = $env:AIRHAND_SERVER_FP,
    [string]$UpdateRepo = $env:AIRHAND_UPDATE_REPO,
    [switch]$Public
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$output = Join-Path $BuildRoot "app-$Configuration"
. (Join-Path $PSScriptRoot 'BuildTools.ps1')
. (Join-Path $PSScriptRoot 'RelaySettings.ps1')
if ($Public) {
    if ($PSBoundParameters.ContainsKey('Server') -or $PSBoundParameters.ContainsKey('ServerFingerprint')) {
        throw '-Public cannot be combined with explicit -Server or -ServerFingerprint.'
    }
    $relay = Resolve-AirhandRelayDefaults -SettingsPath '' -Server '' -ServerFingerprint '' -Public
} else {
    $relay = Resolve-AirhandRelayDefaults -SettingsPath (Join-Path $PSScriptRoot '../../.airhand-build/windows-build-settings.json') -Server $Server -ServerFingerprint $ServerFingerprint
}
Write-Host ('Relay defaults: '+$relay.Origin+'; pinned='+[bool]$relay.Fingerprint+'; updateRepo='+$(if($UpdateRepo){$UpdateRepo}else{'none'}))
$nodeExecutable = Resolve-AirhandNode
$run = Join-Path $BuildRoot ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
New-Item -ItemType Directory -Force -Path $run,$output | Out-Null
function Invoke-Checked([string]$Name, [string]$Program, [string[]]$Arguments) {
    $previousEncoding = [Console]::OutputEncoding
    try {
        if ($Program -eq 'dotnet') {
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        }
        & $Program @Arguments 2>&1 | Tee-Object -FilePath (Join-Path $run "$Name.log") | Out-Host
    } finally {
        if ($Program -eq 'dotnet') { [Console]::OutputEncoding = $previousEncoding }
    }
    if ($LASTEXITCODE -ne 0) { throw "$Name failed ($LASTEXITCODE); logs: $run" }
}
$savedPath = $env:PATH
Push-Location $PSScriptRoot
try {
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if (-not $vs) { throw 'x64 Visual Studio C++ tools are required' }
        & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
    }
    $optimize = if ($Configuration -eq 'Release') { '/O2' } else { '/Od' }
    if ($ResumeAssets -or $ResumeCore) {
        foreach($pair in @(@{folder='Airhand.WinUI';binary='Airhand.WinUI.dll'},@{folder='native';binary='airhand_winui_presenter.dll'})) {
            $binary=Get-Item -LiteralPath (Join-Path $output $pair.binary) -ErrorAction Stop
            $changed=Get-ChildItem -LiteralPath $pair.folder -Recurse -File|Where-Object {$_.FullName-notmatch '[\\/](bin|obj)[\\/]' -and $_.Extension-in@('.cs','.xaml','.csproj','.cpp','.h','.manifest') -and $_.LastWriteTimeUtc-gt$binary.LastWriteTimeUtc}
            if($changed){throw 'Cannot resume: a completed-stage source is newer than its binary.'}
        }
        Write-Host 'Reusing completed managed/native stages.'
    } else {
    Invoke-Checked 'sdk' 'dotnet' @('--info')
    $restore = @('restore', 'Airhand.WinUI/Airhand.WinUI.csproj', '-p:Platform=x64')
    if ($Configuration -eq 'Release') { $restore += '-p:SelfContained=true' }
    if (-not $UpdateLock) { $restore += '--locked-mode' }
    Invoke-Checked 'restore' 'dotnet' $restore
    if ($Configuration -eq 'Release') {
        Invoke-Checked 'build' 'dotnet' @('publish', 'Airhand.WinUI/Airhand.WinUI.csproj', '--no-restore', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:Platform=x64', '-p:PublishSingleFile=false', '-o', "$output/")
    } else {
        Invoke-Checked 'build' 'dotnet' @('build', 'Airhand.WinUI/Airhand.WinUI.csproj', '--no-restore', '-c', $Configuration, '-p:Platform=x64', '-o', "$output/")
    }
    $libs = @('d3d11.lib','dxgi.lib','mfplat.lib','mf.lib','mfuuid.lib','ole32.lib','user32.lib','gdi32.lib','comctl32.lib','shell32.lib')
    Invoke-Checked 'presenter' 'cl.exe' (@('/nologo','/std:c++17','/EHsc','/utf-8','/DUNICODE','/D_UNICODE','/DAVW_BUILD','/MT',$optimize,'/LD','native/presenter.cpp',
        "/Fo$(Join-Path $run 'presenter.obj')", "/Fe$(Join-Path $output 'airhand_winui_presenter.dll')") + $libs + @('delayimp.lib','/link','/DELAYLOAD:mfplat.dll','/DELAYLOAD:mf.dll','/IGNORE:4199', "/IMPLIB:$(Join-Path $run 'presenter.lib')"))
    if ($InputModelsOnly) {
        $model = Join-Path $run 'input-models.exe'
        Invoke-Checked 'input-models-build' 'cl.exe' (@('/nologo','/std:c++17','/EHsc','/utf-8','/DUNICODE','/D_UNICODE','tests/input.cpp',
            "/Fo$(Join-Path $run 'input-models.obj')", "/Fe$model") + $libs)
        Invoke-Checked 'input-models' $model @()
    }
    if ($NativeTests) {
        throw 'Desktop native matrix requires a separately guarded and explicitly scoped run; use -InputModelsOnly for noninteractive validation.'
        Invoke-Checked 'native-tests-build' 'cl.exe' (@('/nologo','/std:c++17','/EHsc','/utf-8','/DUNICODE','/D_UNICODE','tests/presenter.cpp',
            "/Fo$(Join-Path $run 'tests.obj')", "/Fe$(Join-Path $output 'presenter-tests.exe')", "/I$PSScriptRoot/native", (Join-Path $run 'presenter.lib')) + @('ole32.lib','dxgi.lib'))
        Invoke-Checked 'native-tests' (Join-Path $output 'presenter-tests.exe') @()
        $color = Join-Path $run 'native-color.exe'
        Invoke-Checked 'color-build' 'cl.exe' (@('/nologo','/std:c++17','/EHsc','/utf-8','/DUNICODE','/D_UNICODE','../client/tests/native-color.cpp',
            "/Fo$(Join-Path $run 'native-color.obj')", "/Fe$color") + $libs)
        Invoke-Checked 'color-hwnd' $color @()
        Invoke-Checked 'color-composition' $color @('--composition')
        $inputTest = Join-Path $run 'input-tests.exe'
        Invoke-Checked 'input-build' 'cl.exe' (@('/nologo','/std:c++17','/EHsc','/utf-8','/DUNICODE','/D_UNICODE','tests/input.cpp',
            "/Fo$(Join-Path $run 'input.obj')", "/Fe$inputTest") + $libs)
        Invoke-Checked 'input-tests' $inputTest @()
    }
    }
    $launcher = Join-Path $BuildRoot 'AirhandLauncher.exe'
    $launcherResourceScript = Join-Path $run 'launcher.rc'
    $launcherResource = Join-Path $run 'launcher.res'
    $launcherIcon = (Join-Path $output 'Airhand.ico').Replace('\', '\\')
    "IDI_AIRHAND ICON `"$launcherIcon`"" | Set-Content -LiteralPath $launcherResourceScript -Encoding ascii
    Invoke-Checked 'launcher-resource' 'rc.exe' @('/fo', $launcherResource, $launcherResourceScript)
    Invoke-Checked 'launcher' 'cl.exe' @('/nologo','/std:c++17','/EHsc','/utf-8','/DUNICODE','/D_UNICODE','/MT',$optimize,
        'launcher/AirhandLauncher.cpp', $launcherResource, "/Fo$(Join-Path $run 'launcher.obj')", "/Fe$launcher", '/link','/SUBSYSTEM:WINDOWS','shell32.lib','user32.lib')
    if (-not $ResumeCore) {
        Invoke-Checked 'terminal-assets' $nodeExecutable @('terminal/build.mjs',(Join-Path $output 'terminal'))
    }
    if ($Core) {
        $cache=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../.airhand-build'))
        $names=@('CARGO_HOME','RUSTUP_HOME','CARGO_TARGET_DIR','PATH','AIRHAND_SERVER','AIRHAND_SERVER_FP','AIRHAND_UPDATE_REPO');$saved=@{}
        foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
        try {
            if(Test-Path (Join-Path $cache 'cargo/bin/cargo.exe')){$env:CARGO_HOME=Join-Path $cache 'cargo';$env:RUSTUP_HOME=Join-Path $cache 'rustup';$env:PATH="$env:CARGO_HOME/bin;$env:PATH"}
            $env:CARGO_TARGET_DIR=Join-Path $cache 'desktop-target'
            $env:AIRHAND_SERVER=if($relay.Server){$relay.Server}else{$null}
            $env:AIRHAND_SERVER_FP=if($relay.Fingerprint){$relay.Fingerprint}else{$null}
            $env:AIRHAND_UPDATE_REPO=if($UpdateRepo){$UpdateRepo.Trim()}else{$null}
            $coreArgs=@('build','--locked','--manifest-path','core/Cargo.toml');$cargoProfile='debug'
            if($Configuration -eq 'Release'){$coreArgs+='--release';$cargoProfile='release'}
            Invoke-Checked 'core' 'cargo' $coreArgs
            Copy-Item -LiteralPath (Join-Path $env:CARGO_TARGET_DIR "$cargoProfile/airhand_winui_core.dll") -Destination $output
        } finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$saved[$name],'Process')}}
    }
    if ($Smoke) {
        throw "Unguided GUI smoke launch is disabled. Use the guarded read-only UI runner."
        if (-not $Fixture -or -not (Test-Path -LiteralPath $Fixture)) { throw '-Smoke requires an explicit AUD H.264/HEVC 2560x1440 fixture' }
        $evidence = Join-Path $run 'smoke.json'
        $process = Start-Process -FilePath (Join-Path $output 'Airhand.WinUI.exe') -ArgumentList @('--smoke','--fixture',('"' + [IO.Path]::GetFullPath($Fixture) + '"'),'--evidence',('"' + $evidence + '"')) -PassThru
        if (-not $process.WaitForExit(45000)) { $process.Kill(); throw 'Smoke timed out (45s)' }
        if (-not (Test-Path -LiteralPath $evidence)) { throw "Smoke returned no evidence (exit $($process.ExitCode))" }
        $result = Get-Content -Raw -LiteralPath $evidence | ConvertFrom-Json
        if ($process.ExitCode -ne 0 -or $result.exitCode -ne 0) { throw "Smoke failed; see $evidence" }
    }
    Write-Host "WinUI prototype built. Output: $output; logs: $run"
} finally {
    Pop-Location
    $env:PATH = $savedPath
}
