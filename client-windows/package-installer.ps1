#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$VerifiedBuild,
    [string]$BuildRoot = (Join-Path $PSScriptRoot '../../.airhand-build/winui3'),
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../../releases'),
    [string]$OutputFileName = '',
    [switch]$Diagnostics
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

$source = Join-Path $BuildRoot 'app-Release'
$launcherSource = Join-Path $BuildRoot 'AirhandLauncher.exe'

$tauriConf = Get-Content -LiteralPath (Join-Path $repoRoot 'client/src-tauri/tauri.conf.json') -Raw | ConvertFrom-Json
$version = [string]$tauriConf.version
$versionParts = ($version -split '[^0-9]') | Where-Object { $_ -ne '' }
while ($versionParts.Count -lt 4) { $versionParts += '0' }
$versionWithBuild = ($versionParts[0..3] -join '.')

# Locate makensis.exe
$makensis = Get-Command makensis.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
if (-not $makensis) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'tauri\NSIS\makensis.exe'),
        (Join-Path $env:LOCALAPPDATA 'tauri\NSIS-3.13\makensis.exe'),
        'C:\Program Files (x86)\NSIS\makensis.exe',
        'C:\Program Files\NSIS\makensis.exe'
    )
    $makensis = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $makensis) {
    throw 'NSIS (makensis.exe) was not found. Cannot compile the Windows installer.'
}
$nsisRoot = Split-Path $makensis -Parent
if ((Split-Path $nsisRoot -Leaf) -ieq 'Bin') { $nsisRoot = Split-Path $nsisRoot -Parent }
$additionalPlugins = Join-Path $nsisRoot 'Plugins\x86-unicode\additional'

# Stage clean installer payload
$stageWork = Join-Path ([IO.Path]::GetTempPath()) ('airhand-winui-nsis-' + [Guid]::NewGuid().ToString('N'))
$payloadDir = Join-Path $stageWork 'payload'
$appDir = Join-Path $payloadDir 'app'
$docsDir = Join-Path $payloadDir 'docs'
New-Item -ItemType Directory -Force -Path $appDir, $docsDir, $OutputRoot | Out-Null

try {
    if (-not (Test-Path -LiteralPath $launcherSource -PathType Leaf)) {
        throw "Native launcher is missing: $launcherSource. Run build.ps1 first."
    }
    Copy-Item -LiteralPath $launcherSource -Destination (Join-Path $payloadDir 'AirhandLauncher.exe')

    foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
        if ($file.Extension -in @('.pdb', '.log', '.jsonl', '.pem', '.key') -or
            $file.Name -in @('config.toml', 'source-build.json', 'airhand-test-build.txt') -or
            $file.Name -like '*tests.exe') {
            continue
        }
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
        $target = Join-Path $appDir $relative
        New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }

    $required = @(
        'Airhand.WinUI.exe', 'Airhand.WinUI.dll', 'Airhand.WinUI.runtimeconfig.json', 'App.xbf', 'Airhand.WinUI.pri',
        'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'Microsoft.UI.Xaml.dll',
        'airhand_winui_core.dll', 'airhand_winui_presenter.dll',
        'terminal/index.html', 'terminal/terminal.js', 'terminal/terminal.css'
    )
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $appDir $relative) -PathType Leaf)) {
            throw "Release payload is missing $relative. Run build.ps1 -Configuration Release -Core first."
        }
    }
    $runtime = Get-Content -LiteralPath (Join-Path $appDir 'Airhand.WinUI.runtimeconfig.json') -Raw | ConvertFrom-Json -AsHashtable
    if (-not ($runtime.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' -and $_.version -like '10.*' })) {
        throw 'Release payload must include a self-contained .NET 10 runtime.'
    }
    if ($VerifiedBuild) {
        $verified = Get-Content -LiteralPath $VerifiedBuild -Raw | ConvertFrom-Json
        if ($verified.exitCode -ne 0 -or $verified.configuration -ne 'Release') {
            throw 'Expected a successful Release verified-build.json.'
        }
        foreach ($hash in $verified.hashes.PSObject.Properties) {
            $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appDir $hash.Name)).Hash
            if ($actual -ne $hash.Value) { throw "Binary changed after validation: $($hash.Name)" }
        }
    }
    foreach ($check in @('--verify-service-cli', '--verify-console-startup')) {
        $probe = Start-Process -FilePath (Join-Path $appDir 'Airhand.WinUI.exe') -ArgumentList $check -WindowStyle Hidden -PassThru
        try {
            if (-not $probe.WaitForExit(15000)) { $probe.Kill(); $probe.WaitForExit(); throw "Installer payload check $check timed out." }
            if ($probe.ExitCode -ne 0) { throw "Installer payload check $check failed ($($probe.ExitCode))." }
        } finally { $probe.Dispose() }
    }

    # Include Virtual Display Driver (MttVDD) and license files for --install-vdd
    $vddDir = Join-Path $appDir 'vdd'
    New-Item -ItemType Directory -Force -Path $vddDir | Out-Null
    foreach ($vddFile in @('LICENSE.txt', 'MttVDD.dll', 'MttVDD.inf', 'mttvdd.cat')) {
        Copy-Item -LiteralPath (Join-Path $repoRoot "client/src-tauri/windows/vdd/$vddFile") -Destination (Join-Path $vddDir $vddFile)
    }
    $usbipLicense = Join-Path $repoRoot 'client/src-tauri/windows/usbip/LICENSE.txt'
    if (Test-Path -LiteralPath $usbipLicense) {
        $usbipDir = Join-Path $appDir 'usbip'
        New-Item -ItemType Directory -Force -Path $usbipDir | Out-Null
        Copy-Item -LiteralPath $usbipLicense -Destination (Join-Path $usbipDir 'LICENSE.txt')
    }

    Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $docsDir 'LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'collect-diagnostics.ps1') -Destination $docsDir
    @'
@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0collect-diagnostics.ps1"
pause
'@ | Set-Content -LiteralPath (Join-Path $docsDir '收集调试日志.cmd') -Encoding ascii

    $stamp = [DateTime]::Now.ToString('yyyyMMdd-HHmmss')
    $packageType = if ($Diagnostics) { 'winui_diagnostics' } else { 'winui' }
    $setupName = if ($OutputFileName) { $OutputFileName } else { "Airhand_${version}_${packageType}_${stamp}_windows-x64-setup.exe" }
    $setupPath = Join-Path $OutputRoot $setupName
    $diagnosticNote = if ($Diagnostics) {
        '- 诊断版会自动记录画面链路事件。再次冻结时记下本地时间，并在安装了诊断版的电脑上运行 docs\收集调试日志.cmd。' + [Environment]::NewLine
    }
    if ($Diagnostics) {
        "Airhand $version diagnostics $stamp" | Set-Content -LiteralPath (Join-Path $appDir 'airhand-test-build.txt') -Encoding ascii
    }

    @"
Airhand $version Windows WinUI 3 安装版说明

一、安装与系统服务
- 本安装包强制要求管理员权限，默认安装至 C:\Program Files\Airhand。
- 安装过程自动解压全部组件、注册并启动 Airhand Windows 系统服务（LocalSystem，支持锁屏、登录界面与 UAC 窗口控制）、配置开机托盘自启、注册 airhand:// 连接邀请协议与 Windows 防火墙直连规则，并按需安装虚拟显示器驱动与虚拟手柄驱动。
- 程序文件位于安装目录的 app 子目录，根目录保留启动器、卸载程序，并允许放置自有说明文件。随包文档位于 docs 子目录，卸载时保留。升级时保留 app\config.toml 中的本机控制码、密钥、配对关系与“我的设备”列表。

二、远程控制交互与快捷键
- 桌面模式下，鼠标滑入远程画面即可操作，滑出画面就返回本机。自动模式识别到游戏正在控制视角时会锁定鼠标，打开可操作的菜单后可以直接滑出。
- 游戏模式（Raw Input 相对鼠标）：点击远程画面锁定鼠标；默认按 Ctrl+Alt+Home 解锁释放回本机（可在设置中修改），Esc 键直接发送给远端应用。
- 操控窗口：标准 32 DIP 标题栏、原生多屏页签（双屏后台 540p 预热本地切换）、右侧渐进指标条悬浮可查看设备/连接码/链路/性能/编码/丢包影响六项详情。
- 控制台：左侧“我的设备”实时显示“操控中”状态并提供右键菜单（断开连接/重命名/置顶/移除）；本机被桌面远控期间禁止向外反向发起连接。
- 远程终端：有选区 Ctrl+C 复制，无选区发送中断；Ctrl+Shift+C 仅复制；Ctrl+V / Ctrl+Shift+V 粘贴（多行先预览确认）。

三、日志与卸载
${diagnosticNote}- 需要排查问题时，在“设置 → 本机”开启调试模式并确认重启。复现后点“导出调试日志”，选择文件夹保存 ZIP。涉及双机的问题建议两端分别导出。也可以运行 docs\收集调试日志.cmd。排查结束后可关闭调试模式。
- 可通过 Windows“设置 → 应用 → 已安装的应用”或运行安装目录下的 uninstall.exe（需管理员权限）完整卸载服务、防火墙规则、协议注册与程序文件。
"@ | Set-Content -LiteralPath (Join-Path $docsDir '使用说明.txt') -Encoding utf8

    $totalBytes = (Get-ChildItem -LiteralPath $payloadDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
    $estimatedKb = [Math]::Max(1024, [int][Math]::Ceiling($totalBytes / 1024.0))

    $nsiPath = Join-Path $PSScriptRoot 'installer\airhand-winui.nsi'
    $nsisArgs = @(
        '/INPUTCHARSET', 'UTF8',
        '/V2',
        '/WX',
        "/DVERSION=$version",
        "/DVERSIONWITHBUILD=$versionWithBuild",
        "/DPAYLOAD_DIR=$payloadDir",
        "/DOUTFILE=$setupPath",
        "/DREPO_ROOT=$repoRoot",
        "/DESTIMATEDSIZE=$estimatedKb"
    )
    if (Test-Path -LiteralPath $additionalPlugins) {
        $nsisArgs += "/DADDITIONALPLUGINSPATH=$additionalPlugins"
    }
    if ($Diagnostics) {
        $nsisArgs += '/DAIRHAND_DIAGNOSTICS'
    }
    $nsisArgs += $nsiPath

    & $makensis @nsisArgs | Out-Host
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setupPath)) {
        throw "makensis failed with exit code $LASTEXITCODE"
    }

    $setupItem = Get-Item -LiteralPath $setupPath
    $setupHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $setupPath).Hash
    $sumsPath = Join-Path $OutputRoot ("$setupName.sha256")
    "$($setupHash.ToLowerInvariant())  $setupName" | Set-Content -LiteralPath $sumsPath -Encoding ascii

    Write-Output (@{
        installer = $setupPath
        sha256File = $sumsPath
        version = $version
        diagnostics = $Diagnostics.IsPresent
        bytes = $setupItem.Length
        sha256 = $setupHash
        payloadEstimatedKb = $estimatedKb
    } | ConvertTo-Json)
} finally {
    if (Test-Path -LiteralPath $stageWork) {
        Remove-Item -LiteralPath $stageWork -Recurse -Force -ErrorAction SilentlyContinue
    }
}
