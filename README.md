<p align="center"><img src="assets/icon.svg" width="96" alt="Airhand"></p>

<h1 align="center">Airhand</h1>

<p align="center">Low-latency remote desktop with a native WinUI 3 client for Windows and a self-hosted relay.</p>

<p align="center"><b>English</b> · <a href="README.zh-CN.md">简体中文</a> · <a href="https://github.com/sansenhoshi/airhand/releases/latest">Latest release</a></p>

Airhand lets you control a remote computer or share your own desktop with a trusted device. The host and controller find each other through a self-hosted relay and establish an encrypted session. They can send video and audio directly over QUIC when the network permits and use the relay when the direct path is unavailable.

This fork publishes the WinUI 3 client for Windows and an Android app. The repository also contains the Tauri desktop client, iOS app and web console. [Upstream Airhand](https://github.com/sqlpxc/airhand)

## Download and upgrade

| Platform | Package | Installation |
|---|---|---|
| Windows 10 version 2004 or later, or Windows 11, x64 | `Airhand_<version>_windows-x64-setup.exe` | Run setup with administrator rights. Setup registers and starts the Windows host service. |
| Android 7.0 or later | [Airhand 0.4.5 APK](https://github.com/sansenhoshi/airhand/releases/download/v0.4.5/Airhand_0.4.5_android.apk) | Install the APK. An in-place upgrade signed with the same key retains app data. |

The release page provides the packages and `SHA256SUMS.txt`. A Windows in-place upgrade preserves the existing `config.toml`, which contains the relay settings, host identity and pairings. Public packages default to a loopback relay address. Enter your own relay settings on a fresh installation. [GitHub Releases](https://github.com/sansenhoshi/airhand/releases)

## Quick start

1. Set up a relay that both devices can reach. To run it from this fork's source, follow the commands below.
2. On Windows, open **设置 → 网络 → 编辑服务器** (Settings → Network → Edit server). On Android, open **Settings → Network & device**. Enter the same relay address (`host:port`) and certificate SHA-256 fingerprint on both devices.
3. Find the host's six-digit control code under **远程连接 → 允许连接本机** (Remote connection → Allow access to this computer) on Windows or **Share screen** on Android. Get the pairing code for the first connection.
4. Enter the codes or paste the invitation on the controller. On Windows, select **连接桌面** (Connect desktop). Return to a paired device from **我的设备** (My devices). [WinUI 3 user guide](docs/windows.md)

### Run the relay from source

Install Docker with Compose on a machine that both devices can reach, and allow inbound **UDP 4433**. Build the image from this fork.

```sh
git clone https://github.com/sansenhoshi/airhand.git
cd airhand
docker compose build airhand
docker compose up -d --pull never airhand
docker compose logs airhand | grep fingerprint
```

Back up the relay's `data/` directory, which contains the TLS certificate and the database of assigned control codes. [Relay configuration and deployment](docs/deploy.md)

## Why WinUI 3 on Windows

1. **The upstream Tauri client** displayed the remote desktop in WebView2 on Windows. A frontend worker decoded video with WebCodecs' `VideoDecoder` and drew it to an `OffscreenCanvas`. [Upstream source at the fork point](https://github.com/sqlpxc/airhand/blob/6d5011a9d57ef3e7bf15edd4ebc89c1524acd105/client/src/lib/video.ts)
2. **This fork's Tauri client** moved video decoding to Media Foundation and presented video through a Direct3D 11 swap chain in a Win32 window. Tauri and WebView2 still hosted the UI. The remote control experience still fell short of expectations after the video pipeline moved to native code. [Native video implementation in the Tauri client](https://github.com/sansenhoshi/airhand/blob/885735b5eb6c627913b39865d1e1cf7965069563/client/src-tauri/src/native/viewer.cpp)
3. **This fork's WinUI 3 client** retained Media Foundation decoding and D3D11 presentation and moved the console and session UI into native Windows windows. The migration gave the client direct control over the swap chain, UI overlays, window focus and high-rate keyboard and mouse input. These stages, along with decoding and the network round trip, affect how quickly an action produces visible feedback. [WinUI 3 migration commit](https://github.com/sansenhoshi/airhand/commit/2295f58e488587a03245fc953368e20de1e1a2f1)

| Stage | Windows implementation | Why it matters |
|---|---|---|
| Decode and textures | A native media thread uses Media Foundation and D3D11, with hardware decoding and GPU textures where supported. | The C# UI stays outside the per-frame pixel path. |
| Windowed presentation | A `SwapChainPanel` integrates the D3D11 swap chain with WinUI composition. | WinUI hosts the video alongside the title bar, controls and status overlays while the media thread processes frames. |
| Fullscreen and game presentation | Eligible sessions can present through a native child window and a flip-model DXGI swap chain with sync interval zero and tearing allowed. WinUI composition is available for overlays and unsupported configurations. | The native path can reduce local presentation waits. Independent Flip and variable refresh rate depend on Windows, the driver, the display and window state. |
| Keyboard and pointer | Desktop mode maps the pointer to video coordinates. Game mode uses Raw Input for relative motion. The native window handles focus, capture and release. | Desktop apps get absolute positioning and games can receive continuous relative mouse movement. |
| Session and resource scheduling | The Rust core handles networking. The native media thread handles the bounded bitstream queue and swap chain recovery. | The UI thread handles layout and binding while media processing and resource cleanup run independently. |

The Windows host runs as a service for access at the lock screen, sign-in screen and UAC prompts. The optional virtual display driver supports headless hosts and privacy mode. The terminal uses WebView2 and xterm.js in its own pane. Desktop video, audio and input use native code.

Actual frame rate and input-to-display latency also depend on capture, encoding, hardware, display refresh, RTT, loss and the network route. Comparing releases requires measurements under the same conditions. [Media pipeline](docs/architecture.md#video) · [Windows migration and validation notes](docs/windows-winui3/README.md)

### Switching displays

When the host has two displays and supports two video streams, WinUI 3 decodes a low-resolution live stream for the other display in the same session. Desktop hosts with per-stream frame rate support limit the background video to 2 fps. Selecting a tab immediately requests the current session quality. The client shows the decoded preview as soon as it is ready and routes keyboard and mouse input to that display.

When this mode is unavailable, the client prepares the target display on demand, keeps the previous picture visible until the new one is ready, and releases the old presentation resources asynchronously after the switch. [Display controls and status](docs/windows.md#switch-remote-displays)

### Clipboard and files

Clipboard synchronization handles each content type separately. Text reads and writes run in the background and are cached by the system clipboard sequence. When a Windows application uses delayed rendering, Airhand keeps waiting for the current version, but starts reading the new version when the clipboard changes so one stalled read does not block later updates. Screenshots first announce their dimensions, size and hash. The PNG is fetched only when the peer needs to paste it. Compatible Windows peers use the independent file stream and prefer the direct path, with a fallback for older peers.

Copying a file or folder sends only its manifest. The contents are listed and fetched on demand when the peer pastes, with seeking, cancellation and resume from the current offset after a disconnect. For a Windows host running as a service, the signed-in user's tray bridges file clipboard access because Explorer's copied files are not visible to the SYSTEM process. The session control center can disable clipboard sync for the current connection, prepare files or folders, or accept files dropped on the remote surface. [Clipboard and file usage](docs/windows.md#clipboard-and-files) · [Protocol details](docs/architecture.md#files-on-the-clipboard)

### Device presence and desktop previews

The relay now maintains presence for paired devices. After a controller subscribes to **我的设备** (My devices), the relay returns an initial batch and pushes later changes. States include online, offline, unknown and unpaired, together with the last time the relay observed the host online. If the controller itself loses its relay connection, it shows unknown instead of claiming that every device went offline.

Presence uses the host's existing QUIC registration connection. A normal exit updates the state immediately, while a sudden network loss waits for the connection timeout. After a relay restart, the last-observed timestamps are loaded from a sidecar `.presence.cbor` file. Records start offline until the host registers again. Each controller can subscribe to up to 50 paired devices, and the initial statuses are sent as a batch.

An online host that allows previews can return a desktop thumbnail without opening a remote-control session. The host captures it and sends it end-to-end encrypted to the paired controller. The thumbnail is at most 320 pixels on its longest edge, at most 180 pixels high and 256 KiB. It is labeled with its capture time and as a non-live image. Selecting it still enters the session through the normal authenticated connection. [Presence and desktop previews](docs/device-presence.md)

## Direct connections with asymmetric NAT behavior

Some networks let A control B directly while the reverse session uses the relay. This fork extends UDP hole punching so peers can try other endpoints and change which side sends first when port mappings or packet order affect connectivity.

- **Rotate UDP endpoints.** When the primary pair fails, a later round can use an alternate socket with a known NAT mapping or discover a fresh temporary socket through the relay. Either side can switch independently.
- **Let the host send first.** When both peers support it, the host can send the first probes before signaling the controller to send. Either peer can initiate the QUIC handshake, and later sessions can prioritize an order that worked before.
- **Learn the source port from a probe.** A probe with the matching round token can add the observed port on an IP address the peer already advertised. This covers cases where the peer-to-peer mapping uses a different port from the relay-facing mapping.

Direct connectivity depends on both networks' NAT and firewall rules for UDP. Sessions can use the relay when a direct path fails to establish or drops. On Windows, select the device name in the session title bar to check the active route. [How the direct path works](docs/architecture.md#direct-path)

## Daily use

- **Windows** offers independent desktop session windows, saved devices and pairings, display switching, quality controls, remote audio, clipboard and file sharing, a remote terminal and connection details. [WinUI 3 user guide](docs/windows.md)
- **Android** can control a device using touch or trackpad gestures, share its screen, and import or share invitations. Enable the Airhand accessibility service on an Android host to allow remote control. [Android user guide](docs/android.md)
- **Session security** includes end-to-end encryption over the relay, a pairing code for the first connection and certificate pinning for relay identity. [Security details](docs/security.md)

## Source and documentation

| Component | Directory | Guides |
|---|---|---|
| Windows WinUI 3 | `client-windows/` | [User guide](docs/windows.md) · [Installer build guide in Chinese](client-windows/Windows安装包构建指南.md) |
| Android | `android/` | [User guide](docs/android.md) · [APK build](docs/building.md#android-apk) |
| Tauri desktop | `client/` | [User guide](docs/usage.md) · [Build guide](docs/building.md) |
| iOS / iPadOS | `ios/` | [Usage and build](docs/ios.md) |
| Relay and web console | `server/`, `web/` | [Deployment](docs/deploy.md) |
| Shared protocol and transport | `crates/` | [Architecture](docs/architecture.md) · [Development and tests](docs/development.md) |

See the platform and client constraints in [Known limitations](docs/limitations.md).

## License

Airhand is distributed under the MIT License. [License and original copyright](LICENSE)
