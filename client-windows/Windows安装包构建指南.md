# Airhand Windows x64 安装包构建指南

本机依赖就绪后，双击仓库根目录的 [一键构建Windows安装包.cmd](../一键构建Windows安装包.cmd)。脚本使用 Release 和 `-Public` 构建，完成后在窗口显示安装包和 SHA-256 文件的路径。

## 准备环境

- Windows x64 和 PowerShell 7.4 或更高版本（`pwsh`）。
- x64 .NET SDK。具体版本见 [global.json](global.json)。
- Visual Studio 或 Build Tools 的「使用 C++ 的桌面开发」工作负载，包含 x64 MSVC 和 Windows SDK。
- Rust MSVC 工具链（`x86_64-pc-windows-msvc`）和 Node.js 24 LTS。构建脚本也会识别工作区已有的便携 Rust 和本机 Airhand DevTools 里的 Node。
- NSIS 3.x。将 `makensis.exe` 加入 PATH，或使用 NSIS 默认安装目录。

## 构建 Release 并生成安装包

打开 PowerShell 7，进入 Airhand 仓库根目录。

```powershell
Set-Location 'C:\path\to\airhand'
```

如果此工作区已有与锁文件匹配的 `client/node_modules`，可直接执行下面的构建命令。构建脚本会自动查找 Airhand DevTools 内的便携 `node.exe`。

全新检出或前端锁文件变更时，执行 `npm.cmd ci --prefix ./client`。如果 PowerShell 找不到 `npm.cmd`，请安装包含 npm 的 Node.js 24 LTS，并重新打开 PowerShell 7。Airhand DevTools 中仅有 `node.exe` 的便携版本可以构建已有依赖的工作区。

以下命令为每次构建创建独立输出目录。修改控制台代码后，重新执行这一段即可生成新包。

```powershell
$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$buildRoot = Join-Path (Split-Path (Get-Location).Path -Parent) ".airhand-build/windows-$stamp"

./client-windows/build.ps1 -Configuration Release -Core -Public -BuildRoot $buildRoot
./client-windows/package-installer.ps1 -BuildRoot $buildRoot
```

`-Core` 同时编译 Rust 核心。 `-Public` 忽略本机配置里的私有中转地址和指纹。需要指定 GitHub 更新源时，可在构建命令末尾加 `-UpdateRepo owner/repo`。默认检查 `sansenhoshi/airhand` 的公开 Releases。

安装包和同名的 `.sha256` 文件默认写入仓库同级的 `releases` 目录，文件名以 `-windows-x64-setup.exe` 结尾。脚本输出会列出安装包完整路径、版本和 SHA-256。可用 `-OutputRoot` 自定义输出目录。

安装后的目录结构如下。

```text
C:\Program Files\Airhand\
├─ AirhandLauncher.exe
├─ uninstall.exe
├─ app\       完整的 .NET / WinUI 发布文件及其原有相对目录结构
└─ docs\      随包说明与诊断工具
```

启动器是原生轻量程序，服务直接运行 `app\Airhand.WinUI.exe`。用户自行放在安装目录中的说明文件会在升级和卸载时保留。旧版升级时，安装器会将根目录的 `config.toml` 迁入 `app`。

## 检查产物与排查失败

- 编译失败时，查看 `$buildRoot` 下本次构建时间目录中的日志。 `restore.log` 对应 NuGet，`build.log` 对应 WinUI 发布，`core.log` 对应 Rust 核心。
- 打包脚本检查自包含 .NET 10、WinUI、原生 DLL 和终端资源，并在临时目录运行服务入口和控制台启动自检。手头已有同一批产物的 `verified-build.json` 时，可以附加 `-VerifiedBuild <文件路径>` 校验对应文件哈希。
- 安装包包含 .NET 10 x64 运行时。首次安装时，远程终端使用的 WebView2 如有缺失，安装器仍会尝试下载。升级安装需要管理员权限，原安装目录的 `config.toml` 会保留。
