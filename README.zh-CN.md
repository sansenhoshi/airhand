<p align="center"><img src="assets/icon.svg" width="96" alt="Airhand"></p>

<h1 align="center">Airhand</h1>

<p align="center">低延迟远程桌面 · Windows 原生 WinUI 3 客户端 · 支持自建中转</p>

<p align="center"><a href="README.md">English</a> · <b>简体中文</b> · <a href="https://github.com/sansenhoshi/airhand/releases/latest">下载最新版</a></p>

Airhand 可以远程操作电脑，也可以把本机桌面共享给受信任的设备。被控端和控制端通过自建中转找到彼此并建立加密会话。网络条件允许时，两端可通过 QUIC 直传画面和声音。直连不可用时，会话可以走中转。

本分支发布 Windows WinUI 3 客户端和 Android 应用。仓库也保留 Tauri 桌面客户端、iOS 应用和网页控制台的源码。本分支基于 Airhand 上游项目开发。[Airhand 上游项目](https://github.com/sqlpxc/airhand)

## 下载与升级

| 平台 | 安装包 | 安装方式 |
|---|---|---|
| Windows 10 版本 2004 及以上或 Windows 11，x64 | `Airhand_<版本>_windows-x64-setup.exe` | 以管理员权限运行安装程序。安装器注册并启动 Windows 被控服务。 |
| Android 7.0 及以上 | [Airhand 0.4.5 APK](https://github.com/sansenhoshi/airhand/releases/download/v0.4.5/Airhand_0.4.5_android.apk) | 安装 APK。同签名版本可覆盖升级并保留应用数据。 |

发行页提供安装包和 `SHA256SUMS.txt`。Windows 覆盖升级会保留原安装目录的 `config.toml`，其中包含中转设置、本机身份及配对记录。公开安装包使用本机回环地址作为中转默认值，全新安装需配置自己的服务器。[GitHub Releases](https://github.com/sansenhoshi/airhand/releases)

## 快速开始

1. 准备一台两端都能访问的中转服务器。需要从本分支源码部署时，按下面的步骤操作。
2. 在 Windows 打开 **设置 → 网络 → 编辑服务器**，在 Android 打开 **设置 → 网络与本机**。两端填入同一中转地址（`host:port`）和服务器证书的 SHA-256 指纹。
3. 在被控设备上查看 6 位控制码。Windows 在 **远程连接 → 允许连接本机**，Android 在 **共享本机**。首次连接还需要配对码。
4. 在控制端填入号码，或粘贴对方分享的连接邀请。Windows 点击 **连接桌面**。配对后的设备可从 **我的设备** 再次进入。[WinUI 3 客户端使用指南](docs/windows.zh-CN.md)

### 从源码部署中转

在两端都能访问的机器上安装 Docker 和 Compose，并放行入站 **UDP 4433**。使用本分支源码构建镜像。

```sh
git clone https://github.com/sansenhoshi/airhand.git
cd airhand
docker compose build airhand
docker compose up -d --pull never airhand
docker compose logs airhand | grep fingerprint
```

保留并备份中转的 `data/` 目录，其中包含 TLS 证书和控制码数据库。[中转配置与部署说明](docs/deploy.zh-CN.md)

## 为什么 Windows 选择 WinUI 3

1. **上游 Tauri 客户端**在 Windows 上通过 WebView2 显示远程画面。前端 Worker 用 WebCodecs 的 `VideoDecoder` 解码，然后绘制到 `OffscreenCanvas`。[分叉时的上游源码](https://github.com/sqlpxc/airhand/blob/6d5011a9d57ef3e7bf15edd4ebc89c1524acd105/client/src/lib/video.ts)
2. **本分支的 Tauri 版**将视频解码迁到 Media Foundation，用 Direct3D 11 交换链在 Win32 窗口中呈现，界面仍由 Tauri 和 WebView2 承载。接入原生视频管线后，实际远控体验依然没有达到预期。[Tauri 原生视频实现](https://github.com/sansenhoshi/airhand/blob/885735b5eb6c627913b39865d1e1cf7965069563/client/src-tauri/src/native/viewer.cpp)
3. **本分支的 WinUI 3 版**复用 Media Foundation 解码和 D3D11 呈现，将控制台和会话界面迁到 Windows 原生窗口。迁移的重点是让客户端直接协调交换链、界面叠加、窗口焦点和高频键鼠输入。这些环节与解码、网络往返一起，决定了操作后多久能看到画面反馈。[WinUI 3 迁移提交](https://github.com/sansenhoshi/airhand/commit/2295f58e488587a03245fc953368e20de1e1a2f1)

| 环节 | Windows 实现 | 对远控的意义 |
|---|---|---|
| 解码与纹理 | 原生媒体线程使用 Media Foundation 解码，通过 D3D11 渲染，支持时使用硬件解码与 GPU 纹理。 | C# 界面无需接收或逐帧复制完整像素。高分辨率和高帧率下，解码和绘制由媒体线程处理。 |
| 窗口化呈现 | D3D11 交换链通过 `SwapChainPanel` 接入 WinUI 合成。 | 远程画面与标题栏、控制中心、状态提示共享原生窗口。媒体线程持续处理码流，界面线程负责布局和绑定。 |
| 全屏与游戏呈现 | 满足条件时，使用原生子窗口的 DXGI 翻转交换链，以同步间隔 0 提交画面，并允许 tearing。驱动不支持或界面需要显示菜单、提示时可走 WinUI 合成路径。 | 适合对本地呈现等待敏感的会话。实际能否进入 Independent Flip 或使用可变刷新率（VRR），取决于系统、驱动、显示器及窗口状态。 |
| 键盘和鼠标 | 桌面模式将指针映射到远程画面坐标，游戏模式通过 Raw Input 获取相对移动。焦点、捕获和释放由原生窗口管理。 | 桌面应用可以用绝对坐标定位，游戏可以接收连续的相对鼠标移动。释放键鼠后可立即回到本机操作。 |
| 会话与资源调度 | 网络与会话由 Rust 核心处理。媒体线程维护有界码流队列，并处理交换链重建。设备切换、关窗和资源回收通过异步协调完成。 | 界面更新与逐帧媒体处理有清晰的线程边界。切屏时可保留上一帧，等待目标画面就绪。 |

Windows 被控服务提供开机登录前、锁屏与 UAC 界面的访问能力。安装器还可配置虚拟显示器驱动，支持无物理显示器的机器和防窥模式。远程终端在自己的窗格中使用 WebView2 和 xterm.js，桌面会话的画面、声音和键鼠路径由原生代码处理。

实际帧率和操作延迟还取决于被控端的采集与编码、双方硬件、网络 RTT 和丢包、显示器刷新率，以及直连或中转路径。跨版本性能对比需要在同一硬件、画质与网络条件下测量。[媒体管线](docs/architecture.zh-CN.md#画面) · [Windows 迁移与验证记录](docs/windows-winui3/README.md)

### 多屏切换

被控端有两块屏幕且支持双路视频时，WinUI 3 会在同一会话中解码另一块屏幕的低分辨率实时视频。支持逐路限帧的桌面被控端将后台视频限制在 2 fps。点击页签就会请求目标屏恢复当前画质。已就绪的画面可以立即显示，键鼠输入随画面切换到目标屏。

双屏预热不可用时，客户端按需准备目标屏，在新画面就绪前保留原画面，并在切换后异步释放旧的呈现资源。[切屏操作与状态](docs/windows.zh-CN.md#切换远端显示器)

### 剪贴板与文件

剪贴板同步现在按内容类型分别处理。文本读取和写入在后台串行执行，按系统剪贴板序号缓存结果。Windows 延迟渲染内容较慢时会继续等待当前版本，剪贴板已经换内容时优先读取新版本，避免一次卡住拖住后续同步。截图先公告尺寸、大小和校验值，真正的 PNG 在对端需要粘贴时才拉取。支持新能力的 Windows 对端优先使用独立文件流和直连，旧端自动回退兼容路径。

复制文件或文件夹时只发送清单，不立即读取内容。对端粘贴时再按需列目录和读取文件，支持跳读、取消和断线后从当前位置重试。Windows 被控服务由登录用户的托盘桥接文件剪贴板，避免 SYSTEM 身份看不到资源管理器复制的文件。会话控制中心可以关闭当前连接的剪贴板同步，也可以准备文件、准备文件夹或直接拖放到远程画面。[剪贴板与文件使用说明](docs/windows.zh-CN.md#剪贴板与文件) · [协议实现](docs/architecture.zh-CN.md#剪贴板里的文件)

### 设备在线状态与桌面快照

中转服务现在可以为已配对设备维护 presence 状态。控制端订阅 **我的设备** 后，中转先返回一批状态，之后推送变化。状态包括在线、离线、未知和需要重新配对，并记录中转最后观察到的在线时间。控制端自身断网时显示未知，避免把服务器当前不可达误报成设备已经离线。

状态来自被控端已有的 QUIC 注册连接。正常退出会立即更新，突然断网要等连接保活超时。中转重启后从旁路的 `.presence.cbor` 元数据恢复最后在线时间，记录会先显示离线，设备重新注册后变为在线。每个控制端最多订阅 50 台已配对设备，初始状态批量返回。

在线且允许预览的设备可以在不建立远控会话的情况下请求桌面缩略图。预览图由被控端采集后端到端加密传给已配对控制端，最长边不超过 320、最高不超过 180，单张不超过 256 KiB。图片标记采集时间和“非实时画面”，点击后仍通过正常认证连接进入远控。[状态与桌面快照说明](docs/device-presence.md)

## 不对称 NAT 下的直连

有些网络里，A 控制 B 能直连，反过来却只能经中转。本分支扩展了 UDP 打洞策略，遇到端口映射或发包方向影响建链时，两端可以换一组端点、调整发包顺序再试。

- **轮换 UDP 端点。** 主端点打不通时，下一轮可以换用另一条已建立 NAT 映射的备用端点，或通过中转探测新的临时端点。两端可以只换一侧，也可以同时换。
- **支持被控端先发包。** 两端支持时，被控端可先发送首批探测包，再通知控制端开始发包。两边都可发起 QUIC 握手，后续会话也可优先尝试已成功的顺序。
- **学习探测包的源端口。** 收到匹配本轮标记的探测包后，可在对方已公布的 IP 上尝试新观察到的端口，处理直连端口与中转所见端口不同的情况。

实际能否直连取决于双方 NAT 和防火墙的 UDP 策略。直连未建立或中途断开时，可继续通过中转传输。Windows 可点击会话顶栏的设备名，在 **连接详情** 查看当前链路。[直连工作原理](docs/architecture.zh-CN.md#直连)

## 日常使用

- **Windows** 提供独立桌面会话窗口、设备保存与配对管理、显示器切换、画质调整、远端声音、剪贴板与文件、远程终端及连接详情。[WinUI 3 客户端使用指南](docs/windows.zh-CN.md)
- **Android** 支持触屏或触控板式远控，也可共享手机屏幕与导入、分享连接邀请。允许远程操作时，在被控手机上启用 Airhand 无障碍服务。[Android 使用指南](docs/android.zh-CN.md)
- **连接安全** 经中转的会话使用端到端加密。首次连接使用配对码确认设备，客户端可通过固定证书指纹验证中转服务器。[安全说明](docs/security.zh-CN.md)

## 源码与文档

| 组件 | 目录 | 入口 |
|---|---|---|
| Windows WinUI 3 | `client-windows/` | [使用指南](docs/windows.zh-CN.md) · [安装包构建](client-windows/Windows安装包构建指南.md) |
| Android | `android/` | [使用指南](docs/android.zh-CN.md) · [构建 APK](docs/building.zh-CN.md#androidapk) |
| Tauri 桌面客户端 | `client/` | [使用指南](docs/usage.zh-CN.md) · [构建指南](docs/building.zh-CN.md) |
| iOS / iPadOS | `ios/` | [使用与构建](docs/ios.zh-CN.md) |
| 中转与网页控制台 | `server/`、`web/` | [部署指南](docs/deploy.zh-CN.md) |
| 共享协议与传输 | `crates/` | [工作原理](docs/architecture.zh-CN.md) · [开发与测试](docs/development.zh-CN.md) |

[已知限制](docs/limitations.zh-CN.md)涵盖各平台和客户端的约束。

## 许可证

Airhand 使用 MIT 许可证。[许可证与原始版权声明](LICENSE)
