# Windows screenshot clipboard regression

## Confirmed packed-DIB decoding failure (2026-12-03)

A live PixPin clipboard sample exposed `CF_DIB`, `CF_DIBV5` and `CF_BITMAP`, with a 124-byte V5 header, 32-bit `BI_RGB`, zero RGB masks, alpha mask `0xff000000`, and `biSizeImage=0`. The old arboard reader returned `ConversionFailure`, which the application treated as empty. A read-only native sample decoded the same clipboard allocation successfully.

The failing dependency path normalizes this header to `BI_BITFIELDS`; image 0.25.10's packed/no-file-header decoder then skips 12 additional mask bytes even for V4/V5 headers that already contain their masks. This reads pixels at the wrong offset and ends with `failed to fill whole buffer`. The Windows reader now supplies an explicit BMP pixel offset, preserving all pixels and alpha, and falls through PNG/JPEG/MIME image representations, DIB variants and native bitmap handles. Encoded formats use installed Windows WIC decoders. Unknown private encodings are reported, not assumed supported.

`pixpin_rgb_v5_zero_size_header_compatibility` reproduces the failure with synthetic pixels and confirms the corrected path. The read-only live proof additionally observed the same native clipboard sequence returning an image through real `ClipSync::poll`, with no history UI, paste input or clipboard writes:

```powershell
$env:AIRHAND_CLIPBOARD_LIVE_TEST='1'
cargo test --locked --features clipboard-diagnostics --lib live_image_reaches_session_poll_without_history_or_paste -- --ignored --nocapture
```

It requires an existing image clipboard. It checks pixel equality in memory and never prints pixel bytes, including on failure. It does not prove a different computer's QQ/WeChat clipboard has the same failing header.

## Portable controller-side investigation

```powershell
cargo build --locked --release --features clipboard-diagnostics --example airhand-clipboard-inspector
```

Run the resulting executable on the controller where the screenshot is copied. Passive mode enumerates metadata only. Click the image-read button after copying a screenshot, wait for the button to re-enable, select the same image in local Win+V, then click image-read again. It logs the old arboard result, the actual current reader's classification, the native reader's selected format/decoder and each error. Logs go to `%LOCALAPPDATA%\Airhand\diagnostics\clipboard-*.jsonl`. It never writes the clipboard, stores image/text content or uploads logs. Finish both samples before copying log text, because copying the log itself changes clipboard content.

The diagnostics feature is opt-in and is not enabled in the installer. The Windows image reader itself is enabled normally.

The image path shares the desktop clipboard synchronizer with text and files. Windows service hosts read and write clipboard values through the existing authenticated user-tray pipe, so delayed screenshot providers are accessed by the interactive user. Image payloads use their own 32 MiB pipe budget; file chunks retain their previous limits.

Screenshot providers can expose an empty text placeholder or descriptive/OCR text alongside their image. Format selection is files, then image, then text. Empty reads are retried after a short negative-cache interval and do not consume the session's clipboard revision. Windows revision tracking combines the native sequence and format-change notifications. On connection or re-enabling clipboard sync, the controller also considers the current clipboard once.

## Automated checks

From `client/src-tauri`:

```powershell
cargo test --locked --lib clipboard
cargo test --locked --lib winsvc::clip
cargo test --manifest-path ../../Cargo.toml --locked -p airhand-proto -p airhand-link --all-features
```

Regular tests cover image/text format priority, an image becoming ready after an empty read with the same revision, large PNG pixel roundtrips, actual pipe framing and request/reply handlers with a synthetic clipboard backend, message-specific size limits, and refresh on connect/re-enable. The synthetic backend tests do not demonstrate successful Windows clipboard paste or a SYSTEM/user identity transition.

The optional native delayed-render test uses a child process with a private window station and desktop:

```powershell
cargo test --locked --lib delayed_screenshot_without_history_or_paste -- --ignored --nocapture
```

It publishes delayed PNG with empty text, PNG with descriptive text, and a provider that becomes ready later, requests `WM_RENDERFORMAT` through the real reader, checks RGBA pixels, and exercises real user clipboard read/write handlers through the pipe. It never opens history or generates a paste input. It must be allowed to create a private window station. If `CreateWindowStationW` is denied, the test fails before touching any clipboard; do not count it as passed or substitute the user's shared clipboard. This environment returned `E_ACCESSDENIED` for that setup.

## Two-machine acceptance still required

Update both computers, including the host service/agent and logged-in tray process. Verify both directions with the installed build, without opening clipboard history or pasting on the source computer first:

- Windows Snipping Tool and the user's usual screenshot application.
- Screenshot with an empty/description/OCR text representation, and image-only copies.
- Screenshots around 5–6 MiB and larger 1440p images within the 32 MiB PNG limit.
- A screenshot copied before connecting, and before re-enabling sync.
- Consecutive screenshots, text after an image, image after text, files, and reconnect.

A failed local native-test prerequisite, a format-policy unit test, or a successful PNG pixel roundtrip is not evidence that the two-machine paste issue is resolved.
