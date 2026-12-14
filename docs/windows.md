# Airhand WinUI 3 user guide

[简体中文](windows.zh-CN.md) · [Project home](../README.md)

This guide uses the menu labels shown in the Windows x64 client. The same installation can control other devices and accept connections to this PC.

## Install or upgrade

1. Run `Airhand_<version>_windows-x64-setup.exe` as an administrator on Windows 10 version 2004 or later, or Windows 11 x64. Setup registers and starts the Windows host service. [Latest release](https://github.com/sansenhoshi/airhand/releases/latest)
2. Select the virtual display driver if this PC will be controlled with its monitor off, used as a headless host, or used with privacy mode. The remote terminal requires the WebView2 Runtime, which setup tries to install if missing.
3. Open Airhand from Start or choose **打开控制台** (Open console) from its system tray menu. To upgrade, run the new installer over the existing directory to retain `config.toml`.

## Configure the relay

Both devices need access to the same relay. Fresh public installations default to a loopback address. [Run a relay from source](../README.md#run-the-relay-from-source)

1. In the Windows console, open **设置 → 网络 → 编辑服务器** (Settings → Network → Edit server).
2. Enter the relay address and port, such as `relay.example.com:4433`, and its SHA-256 certificate fingerprint. Select **保存服务器** (Save server).
3. Check the server status at the top of the console. Repeat on the other device. On Android, use **Settings → Network & device**.

The saved relay applies to both the host and controller on this PC. To troubleshoot a direct connection, you can temporarily enable **强制中转** (Force relay) under **设置 → 网络** and check the session's connection details. [Relay and certificate configuration](deploy.md)

## Connect and manage pairings

### Control another device

1. Get the host's six-digit control code and, for the first connection, its six-digit pairing code.
2. Under **远程连接 → 连接到远程电脑** (Remote connection → Connect to a remote computer), enter the control code. Expand **填写配对码（可选）** to enter the first-time pairing code, then select **连接桌面** (Connect desktop). If the host sent an invitation, paste it into the control code field and review the details before connecting.
3. Connected devices appear under **我的设备** (My devices). Their status can be online, offline, unknown or unpaired, with the last observed online time when available. Open a device's details and select **进入桌面** (Enter desktop) in the preview. The details page also provides device status and actions to rename, pin or remove the device.

A previously paired device usually needs only its control code. If Airhand reports a changed identity, verify the device with its owner before updating the old pairing.

An online device that allows previews can provide a desktop thumbnail with a capture time. The thumbnail helps you choose a device and is not a live view. An offline device keeps its cached thumbnail, but new desktop or terminal connections are disabled.

### Allow a connection to this PC

Find **本机控制码** (This PC's control code) under **远程连接 → 允许连接本机**. For first-time pairing, select **显示** (Show) beside the pairing code. **复制连接码** (Copy connection code) creates an invitation containing pairing information. Share it only with people you trust.

Use **停止共享** (Stop sharing) in the host card or tray to disconnect current incoming sessions. To remove a controller's trust, open its details under **设置 → 本机 → 已授权设备** (Settings → This PC → Authorized devices) and select **撤销此控制端的配对** (Revoke this controller's pairing). Its next connection will require pairing again. To change either code, open **设置 → 号码管理** (Settings → Code management). [Security details](security.md)

## Control a remote desktop

Each desktop session opens in its own window. The title bar contains the device name, display tabs, performance statistics and **控制中心** (Control Center). Select the device name for connection details or hover over the statistics for a summary.

During desktop control, the Windows controller and host ask Windows to keep the display on and prevent idle sleep. The normal idle policy resumes after the last desktop session ends. When connecting to a PC with its display off, Airhand can show the first available image while the display wakes. If only pointer updates follow, Airhand restarts desktop capture within the same session.

| Task | Where to find it |
|---|---|
| Fullscreen and local zoom | Use **控制中心 → 窗口** (Control Center → Window). Choose fullscreen, fit to window, actual size at 1:1, or a zoom level. Scroll when the image is larger than the window. |
| Adjust stream quality | Use **控制中心 → 画质** (Control Center → Quality) for presets, bitrate, frame rate, stream resolution, codec and adaptive bitrate. The session menu offers 24, 30, 60, 90 and 120 fps. Codec availability depends on both devices. |
| Change the host's desktop resolution | Use the display menu in Control Center when the host supports it. Stream resolution controls the size of the transmitted video. Local zoom controls its size in the controller window. |
| Use the mouse and keyboard | **控制中心 → 鼠标与触控** (Control Center → Mouse and touch) offers automatic, desktop and game modes. Move into the video to operate in desktop mode. Click the video in game mode to capture the mouse and send relative motion through Raw Input. |
| Return input to this PC | Press **Ctrl+Alt+Home** or choose **控制中心 → 会话 → 释放键鼠** (Control Center → Session → Release input). With keyboard navigation, press **Tab** to focus the remote video and **Enter** to capture input. Change the release shortcut under **设置 → 外观 → 将远程键鼠释放到本机**. |
| Play audio or forward your microphone | Use **控制中心 → 声音** (Control Center → Sound) for remote playback, local volume and microphone forwarding on supported hosts. |
| Send a system shortcut | Use **控制中心 → 工具快捷键** (Control Center → Shortcuts) to send shortcuts such as Win or Alt+Tab to the host. |
| Enable privacy mode | Select **控制中心 → 安全与防窥 → 遮蔽对端屏幕与键鼠** and wait for confirmation. A Windows host needs the virtual display driver. |

For stuttering video, check the route, actual codec and statistics in the connection details. You can lower the stream resolution or frame rate in the current session. Set the default for new connections from **设置 → 连接画质** (Settings → Connection quality).

### Switch remote displays

Select a display tab in the session title bar or choose **切换下一个屏幕** (Switch to next screen) in Control Center. With keyboard focus on the tabs, use the left or right arrow key to move focus, then press **Enter** or **Space** to select.

- When the host has two displays and supports two video streams, Airhand keeps a live stream of the other display with a 540-pixel short-edge limit. Desktop hosts that support per-stream frame rates send up to two frames per second in the background. Hover over a tab to check its status. Selecting a tab requests the session quality and frame rate immediately and shows the decoded preview as soon as it is ready.
- If the background stream is still starting, the switch waits for the target picture. With more than two displays, a host that supports just one video stream, or a preparation failure, Airhand loads the selected display on demand and keeps the previous picture visible until the target is ready.

For a slow switch, select the device name in the title bar and open **最近一次切屏耗时** (Last display switch timing) in the connection details. With two streams, Airhand tracks when the picture becomes ready and when the keyframe for restoring quality is queued.

### Clipboard and files

Enable **当前连接剪贴板同步** (Clipboard sync for this connection) under **控制中心 → 剪贴板与文件**. To type clipboard text as keystrokes, focus the target field on the host and choose **将剪贴板文本输入到远端**.

Text synchronization avoids publishing intermediate values while the local clipboard is being written. When a Windows application uses delayed rendering, a screenshot or large value may become available later. Airhand keeps waiting for the current clipboard version, but lets a newer clipboard version supersede a slow old read. Screenshots first send their dimensions, size and SHA-256 hash. The peer fetches the PNG only when it pastes it.

File synchronization separates the manifest from the content.

1. Choose **准备文件（远端粘贴）…** or **准备文件夹（远端粘贴）…**, or drag local files onto the remote video. Airhand announces names, kinds, sizes and modification times first.
2. After Airhand reports they are ready, paste into the host's destination folder. It then lists directories and fetches file content on demand. Explorer seeking, cancellation and changing read speed are handled by the file stream's credit window and current offset.
3. Verify the files on the host. If the direct path drops, Airhand retries from the interrupted offset. Prepare the files again after reconnecting or replacing the clipboard offer.

Compatible Windows peers prefer the direct path for screenshots and file streams. When only the relay is available, file transfer is subject to the server's `AIRHAND_MAX_FILE_SIZE`. The **当前连接剪贴板同步** switch covers text, screenshots and files.

## Remote terminal

On the connection page, enter the control code and choose **更多操作 → 远程终端** (More actions → Remote terminal). The same action is available in a saved device's details. A Windows host must allow terminal access under **设置 → 本机 → 允许远程终端**, and the Windows controller needs the WebView2 Runtime.

| Shortcut | Action |
|---|---|
| `Ctrl+C` | Copies the selection or sends an interrupt if nothing is selected. |
| `Ctrl+Shift+C` | Copies the selection. |
| `Ctrl+V` or `Ctrl+Shift+V` | Pastes text. Multiline text opens a confirmation preview. |

## Reconnect, close or quit

- During reconnection, the last frame stays visible behind a darkened overlay. Choose **立即重试** (Retry now) or **停止重试** (Stop retrying) when available.
- Closing a desktop window ends that session. If you close the console with active outgoing desktop or terminal sessions, review the prompt. The local Windows host service continues running.
- Choose **退出 Airhand 并停止本机被控服务** (Quit Airhand and stop the local host service) from the system tray when you want to stop the host too.

## Updates and troubleshooting

Use **设置 → 版本与更新 → 检查更新** (Settings → Version and updates → Check for updates), then **前往下载** (Go to download).

| Symptom | What to check |
|---|---|
| Relay offline or certificate mismatch | Check the relay address, UDP port and fingerprint on both devices. Confirm any certificate change with the relay administrator. |
| Device missing or pairing failed | Check that the host is online and verify its current control and pairing codes. |
| Slow video or display switching | Open the connection details and record the direct or relay route, actual codec, frame rate and time of the issue. |
| Desktop works but the terminal fails to open | Check terminal permissions on the host and the WebView2 Runtime on the Windows controller. |

To collect diagnostics, start `Airhand.WinUI.exe --console --diagnostics` and reproduce the issue. If Airhand is already running in the tray, quit that instance when you can interrupt its sessions. Then run **收集调试日志.cmd** from the installation directory. Share the ZIP created on the desktop and the time of the issue. Test builds with logging enabled can collect diagnostics without the launch flag.

For source builds, see the [Windows installer build guide in Chinese](../client-windows/Windows安装包构建指南.md).
