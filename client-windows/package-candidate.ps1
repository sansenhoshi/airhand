#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VerifiedBuild,
    [string]$BuildRoot=(Join-Path $PSScriptRoot '../../.airhand-build/winui3'),
    [string]$OutputRoot=(Join-Path $PSScriptRoot '../../releases')
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$BuildRoot=[IO.Path]::GetFullPath($BuildRoot);$OutputRoot=[IO.Path]::GetFullPath($OutputRoot)
$verified=Get-Content -LiteralPath $VerifiedBuild -Raw | ConvertFrom-Json
if($verified.exitCode-ne0-or$verified.configuration-ne'Release'){throw 'A successful Release verified-build.json is required'}
$source=Join-Path $BuildRoot 'app-Release'
foreach($hash in $verified.hashes.PSObject.Properties){
    if((Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $source $hash.Name)).Hash-ne$hash.Value){throw "Binary changed after validation: $($hash.Name)"}
}
$name='Airhand-WinUI-Candidate-'+[DateTime]::Now.ToString('yyyyMMdd-HHmmss')+'-x64'
$directory=Join-Path $OutputRoot $name;$zip="$directory.zip"
if((Test-Path $directory)-or(Test-Path $zip)){throw 'Candidate output already exists'}
New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null
New-Item -ItemType Directory -Path $directory | Out-Null
foreach($file in Get-ChildItem -LiteralPath $source -Recurse -File){
    if($file.Extension-in@('.pdb','.log','.pem','.key')-or$file.Name-eq'config.toml'-or$file.Name-like'*tests.exe'){continue}
    $relative=[IO.Path]::GetRelativePath($source,$file.FullName);$target=Join-Path $directory $relative
    New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $target
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../LICENSE') -Destination (Join-Path $directory 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'collect-diagnostics.ps1') -Destination $directory
$name | Set-Content -LiteralPath (Join-Path $directory 'airhand-test-build.txt') -Encoding ascii
@'
@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0collect-diagnostics.ps1"
pause
'@ | Set-Content -LiteralPath (Join-Path $directory '收集调试日志.cmd') -Encoding ascii
@'
@echo off
start "" "%~dp0Airhand.WinUI.exe" --console %*
'@ | Set-Content -LiteralPath (Join-Path $directory '打开控制台.cmd') -Encoding ascii
@'
Airhand Windows WinUI 3 可运行候选版

运行：解压整个目录，双击“打开控制台.cmd”。不要单独移动exe或dll。
直接运行 Airhand.WinUI.exe 会尝试在后台启动托盘。左键单击托盘图标打开控制台，右键单击打开菜单，悬停可查看被控状态。
本机需要.NET 10 x64运行时；Windows App SDK资源随包。阶段仅终端需要现有WebView2 Runtime。

调试：此测试包启动时自动生成 JSONL 日志，位于 %LOCALAPPDATA%\Airhand\WinUI-Test\diagnostics。
复现后双击“收集调试日志.cmd”，将桌面上的 Airhand-diagnostics-*.zip 与故障出现的本地时间一起发给开发者。
脚本分别收集最近五份显示日志和连接路径日志。连接日志记录会话编号、拨号方向、候选地址类别和端口、握手结果、探测回声和视频路径，不记录IP地址、配置、控制码、配对码、密钥、剪贴板、终端内容或屏幕画面。排查直连时两台电脑各收集一份。

数据：自动定位已装Airhand的原config.toml；未找到时在界面选择原配置文件。
不附带配置/控制码/密钥/证书，不在新目录自动创建另一套身份。
与原托盘互斥；原客户端正在运行时请先按既有方式退出，再启动候选版。
收起控制台后会话继续运行，可左键单击托盘图标返回。右键菜单提供「打开控制台」「断开连接」「退出」三项。
确认「断开连接」会结束当前传入会话及本机发起的桌面、终端会话。本机被控服务继续运行。退出时会说明将结束的会话和服务。进入「设置 → 本机」可停止共享或切换「允许远程终端」。

本轮交互与快捷键：
- 桌面 / 自动模式：鼠标滑入远程画面即自动无抢占接管键鼠，滑出画面即释放回本机（键盘聚焦画面时也可按 Enter 接管）。
- 游戏模式（Raw Input 相对鼠标）：点击远程画面锁定鼠标；默认按 Ctrl+Alt+Home 释放回本机（可在设置中修改），Esc 留给远端应用。
- 操控窗口：标准 32 DIP 标题栏、原生多屏页签（双屏后台 540p 预热本地切换）、右侧渐进指标条悬浮查看六项连接与丢包详情。
- 控制台：左侧“我的设备”实时展示“操控中”状态并支持右键菜单（断开连接/重命名/置顶/移除）；本机被桌面远控期间禁止反向发起远控。
- 远程终端：有选区 Ctrl+C 复制，无选区发送中断；Ctrl+Shift+C 仅复制；Ctrl+V / Ctrl+Shift+V 粘贴（多行先预览确认）。

已接：真实连接、MF/D3D11原生视频、桌面悬停与游戏相对鼠标/高分屏光标、多屏控制中心、设备在线状态与快照、配对管理、后台生命周期、原生声音/麦克风路径及 UIPI 防卡键重试。
C09阶段例外：仅终端使用本地WebView2/xterm，支持真实ConPTY、Unicode及消费确认。
此压缩包为绿色免安装候选版（不注册或替换系统服务/驱动）；如需注册系统服务（支持锁屏/登录界面/UAC 控制）及驱动，请使用管理员权限运行 Windows 安装包（*-setup.exe）。
'@ | Set-Content -LiteralPath (Join-Path $directory '使用说明.txt') -Encoding utf8
$files=Get-ChildItem -LiteralPath $directory -Recurse -File | ForEach-Object {
    @{path=[IO.Path]::GetRelativePath($directory,$_.FullName);bytes=$_.Length;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash}
}
@{candidate=$name;createdUtc=[DateTime]::UtcNow.ToString('o');verifiedBuild=(Get-Item -LiteralPath $VerifiedBuild).FullName;files=@($files)} |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $directory 'manifest.json') -Encoding utf8
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($directory,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
$item=Get-Item -LiteralPath $zip
Write-Output (@{directory=$directory;zip=$zip;bytes=$item.Length;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash}|ConvertTo-Json)
