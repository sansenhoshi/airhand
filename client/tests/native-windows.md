# Windows native video regression

## Mouse back/forward buttons

`tests/native-buttons.cpp` attaches the actual video WndProc to real HWNDs and exercises `WM_XBUTTONDOWN/UP`. It validates protocol edges for both side buttons, five-button UI masks, capture retention while another side button is held, focus-loss release, preview isolation, injected-input loop suppression, ordinary buttons/wheels, and suppression of local navigation. It installs no hooks, calls no `SendInput`, starts no remote session, and does not move the pointer. The test briefly owns focus and restores the previous foreground window on completion.

Compile it with MSVC C++17 and the same libraries as `native-color.cpp`. The Rust test `side_buttons_map_to_native_xbuttons_and_release_all_releases_both` separately checks the receiver's XBUTTON flags, IDs and release-all batch without injecting real system input. A physical two-computer mouse/driver test remains separate from these native message and mapping checks.

The shipped Windows console keeps the existing React components in WebView2. Each visible video stream has an embedded Win32 child, a Media Foundation decoder and a D3D11 swap chain. The same authenticated session continues to own video, clipboard, files and audio; moving a video child does not connect again.

Tauri uses `DeviceEventFilter::Always` because its unused Raw Input keyboard registration interferes with low-level keyboard hooks while the app is foreground. The native presenter registers its own raw mouse input. Keyboard hooks run independently of decoder and GPU work. Entering an interactive video child acquires input automatically while its root is already foreground; it never raises a background window. Leaving releases remote keys, except during an active drag or relative capture. Holding Escape for one second returns local control until leave/reentry or an explicit click.

Desktop mode renders session cursor RGBA shapes as native HCURSORs, including cached slots, visibility, hotspot, full-display scale, zoom/crop and device pixel ratio. New stream windows replay the session's cursor cache. Game mode keeps the cursor in the remote frame. D3D11 reuses the video processor while input/output sizes are unchanged and limits device frame latency to one. Encoded packets wake the rendering thread immediately; asynchronous MFT output uses a 2ms high-resolution waitable timer instead of a timeout rounded to the normal system timer tick.

## Color fidelity

Windows hardware encoders label input and output as BT.709 limited-range video. The native presenter explicitly converts studio-range BT.709 NV12 to full-range RGB and disables automatic video processing and supported video filters, including edge enhancement, denoising, contrast and saturation adjustments. CPU-decoded NV12 textures use render-target binding so they can be opened by the video processor.

From an x64 Visual Studio Developer PowerShell, run the following in `client`. The standalone regression uses a hidden window, reads actual swap-chain pixels for 16 grayscale and color patches at 1:1, upscale and downscale sizes, checks processor reuse, and verifies that automatic processing and all supported filters are disabled. A channel error greater than 3 fails; this tests video conversion, not monitor calibration or HDR tone mapping.

```powershell
cl /nologo /std:c++17 /EHsc /utf-8 /DUNICODE /D_UNICODE tests/native-color.cpp /Fo"$env:TEMP/airhand-native-color.obj" /Fe"$env:TEMP/airhand-native-color.exe" d3d11.lib dxgi.lib mfplat.lib mf.lib mfuuid.lib ole32.lib user32.lib gdi32.lib comctl32.lib
& "$env:TEMP/airhand-native-color.exe"
```

With ffprobe on PATH, inspect actual hardware-encoded bitstream metadata from `client/src-tauri`:

```powershell
cargo test --locked --lib hardware_bitstream_signals_bt709_limited_range -- --ignored --nocapture
```

This probes every available H.264, HEVC and AV1 hardware encoder and requires the emitted stream to report `tv` range and BT.709 matrix, transfer and primaries. It fails if no encoder is tested. An unavailable codec is reported and skipped.

## Cursor shape fidelity

`tests/native-cursor.cpp` creates actual HCURSORs through the native viewer and draws them with DrawIconEx into memory DIBs. It creates no windows or hooks and never moves or replaces the user's pointer. Run it from an x64 Visual Studio Developer PowerShell in `client`:

```powershell
cl /nologo /std:c++17 /EHsc /utf-8 /DUNICODE /D_UNICODE tests/native-cursor.cpp /Fo"$env:TEMP/airhand-native-cursor.obj" /Fe"$env:TEMP/airhand-native-cursor.exe" d3d11.lib dxgi.lib mfplat.lib mf.lib mfuuid.lib ole32.lib user32.lib gdi32.lib comctl32.lib
& "$env:TEMP/airhand-native-cursor.exe"
```

The regression checks one-pixel I-beam strokes, right edges, bottom-right pixels and fully transparent shapes at 35%, 50%, 73%, 100%, 150% and 200% scale. It verifies actual composited values for semi-transparent white and colored pixels, slot-cache reuse, scaled non-square dimensions/hotspots, and rejection of malformed hotspots. Scaling integrates pixel coverage in premultiplied space, then stores straight BGRA in the HCURSOR bitmap so Windows does not apply alpha twice. An AND mask preserves fully transparent shapes even when all alpha values are zero. Hotspots use the rounded output dimensions.

## Regular checks

The repository-root `build-windows.ps1` (PowerShell 7.4+) installs dependencies from `package-lock.json`, runs frontend type checking and tests, desktop library tests, and the native color and cursor pixel regressions. Its default mode only validates. Add `-HardwareColorCheck` to inspect actual hardware bitstream metadata; add `-Package` only when an installer is wanted. Packaging runs after successful checks. Relay settings come from explicit parameters, environment variables, or the local `../.airhand-build/windows-build-settings.json` outside the Git repository. Each run writes logs to a separate timestamped directory; successful packaging also saves a verified installer copy and SHA-256 metadata there. The script never installs the application.

```powershell
pwsh -ExecutionPolicy Bypass -File ./build-windows.ps1 -HardwareColorCheck
# Only when ready to package:
pwsh -ExecutionPolicy Bypass -File ./build-windows.ps1 -Package -HardwareColorCheck
```

From `client`, run `npm test`. From `client/src-tauri`, run:

```powershell
cargo test --locked --lib
cargo test --manifest-path ../../Cargo.toml --locked -p airhand-proto -p airhand-link --all-features
cargo check --manifest-path ../../Cargo.toml --locked -p airhand-mobile
```

## Actual native decoding

Prepare Annex B H.264 and HEVC fixtures named `test-1440p60.h264` and `test-1440p60.hevc`, each with access-unit delimiters, at least 120 frames at 2560×1440/60 fps, and a keyframe every 60 frames. Point `AIRHAND_NATIVE_TEST_DIR` at that directory, then run:

```powershell
cargo test --locked --lib native_window_decodes_and_presents_h264_and_hevc_1440p60 -- --ignored --nocapture
```

This submits actual encoded frames at 60 fps, switches H.264 → HEVC → H.264, reads the real swap-chain pixels, records mean/p95/max presentation intervals, verifies video-processor reuse, and exercises physical shortcut injection and local control isolation. It also checks no-click hover, cross-edge dragging/release, preview isolation, long-Escape bypass/reentry, and native RGBA/cached cursor scaling and hotspots. Decoder enumeration alone is not a pass. Keep the test window foreground on an unlocked interactive desktop.

## Original WebView2 components with native video

Start the local development relay at `127.0.0.1:4433`, without a pinned certificate in the test build, and start Vite at `http://localhost:1420`. In another shell run:

```powershell
cargo test --locked --features native-gui-tests --lib hybrid_webview_original_components_and_native_video -- --ignored --nocapture
cargo test --locked --lib e2e_native_authenticated_session_handoff -- --ignored --nocapture
```

The opt-in feature embeds the GUI manifest needed by Cargo's test executable. It does not enable any testing commands in the shipped application. The GUI test uses the normal console connection and original components. It checks local-device code-card dimensions/type/baselines and copy feedback (using a command spy so the user's clipboard stays intact), native pixel readback, the quality popover's actual HWND region, 22 system-key edges, release of held Ctrl on pointer leave or local-control focus, hover reentry without clicking, local slider keyboard input, native game/desktop mouse confinement, window resize, popout reparent/close/reattach, zoom/scroll, fullscreen/restore, the overview grid, H.264 switching and credential resume. During shortcut verification it records the controller's input rather than executing system shortcuts against the same desktop acting as host.

The authenticated-session test separately verifies captured HEVC video, one host session, zero video packets sent to the WebView decoder, disconnect and credential resume. Run interactive tests sequentially so their windows do not compete for focus.

## Separate-machine acceptance

Local RTX 4070 Ti SUPER results do not validate an Intel controller GPU. Still run the following on two updated Windows computers:

- Actual HEVC decode and native presentation at 2560×1440/60 fps on the controller's Intel GPU, including H.264 fallback.
- Physical display switching, simultaneous streams and display popouts, mixed-DPI movement, resize/fullscreen and reconnect.
- Win+V, Win+Shift+S and PrintScreen acting on the remote computer, with local toolbar typing isolated and held keys released on focus loss.
- Bidirectional screenshot paste, text and file clipboard sync. Both endpoints must support the new 32 MiB PNG limit. Pixel roundtrip and local relay tests do not prove successful two-machine paste.
